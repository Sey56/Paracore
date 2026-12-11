using Autodesk.Revit.DB;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Loading a loadable family — <c>.rfa</c> — from the installed Revit library.
    ///
    /// <para><b>Why this exists (2026-12-11).</b> The REPL channel refuses
    /// <c>Document.LoadFamily</c> by name, along with <c>OpenDocumentFile</c>, <c>Import</c>,
    /// <c>SaveAs</c> and <c>Export</c>. The reason is sound — each of those is a file primitive
    /// wearing a Revit hat, and the channel must not be able to read or write an arbitrary path.
    /// But refusing the primitive also refused the legitimate job: place a structural section,
    /// put a WC pan in a wet core, drop in a door. Without it an agent can only build system
    /// families, which is most of what this product's models are not.</para>
    ///
    /// <para>⚠⚠ <b>Two separate causes, measured 2026-12-11, and only one of them was the
    /// sandbox.</b> On the unrestricted Forge channel <c>Doc.LoadFamily</c> returned
    /// <c>false</c> with NO exception, from three different library files, on a document that
    /// was writable and not detached. The cause was the missing transaction:
    /// <c>LoadFamily</c> modifies the document, so outside a transaction Revit declines and
    /// reports it the same way it reports "already loaded". Wrapped in
    /// <c>Transact(...)</c> the same call returned <c>true</c> and the family appeared (86 → 87
    /// families). <b>So the loader was never broken.</b> The regression was the channel
    /// refusal, and a false negative from calling it untransacted.</para>
    ///
    /// <para><b>What this class does instead of lifting the ban.</b> The same rule as
    /// <see cref="Files"/>: raw <c>System.IO</c> stays refused, and every path here is resolved
    /// at RUNTIME against a set of allowed roots. A compile-time symbol walk cannot check a
    /// path VALUE — <c>..\..</c>, a junction and a device prefix all defeat a static test — so
    /// the check has to happen where the value exists. <see cref="Resolve"/> delegates to
    /// <see cref="Files.ResolveIn"/>, which already canonicalises, rejects device paths and
    /// alternate data streams, resolves reparse points and re-checks containment after each
    /// segment.</para>
    ///
    /// <para><b>What is allowed:</b> the installed Revit libraries
    /// (<c>%ProgramData%\Autodesk\RVT *\Libraries</c>), the agent workspace
    /// (<see cref="Files.Root"/>), and the folder the open document lives in — the last because
    /// a project-specific family sits next to its project, and reading a <c>.rfa</c> from the
    /// folder the user chose is what a person does. All three are READ for family content only;
    /// nothing here writes.</para>
    /// </summary>
    public static partial class ScriptApi
    {
        /// <summary>
        /// Loadable-family access: find a library <c>.rfa</c>, load it, and pick one of its types.
        /// </summary>
        public static class Families
        {
            /// <summary>
            /// The folders a family path may point into. Computed per call: the library folder
            /// moves with the Revit version, and the document folder changes with the document.
            /// </summary>
            public static IReadOnlyList<string> Roots
            {
                get
                {
                    var roots = new List<string>();

                    // Newest Revit first — if both 2025 and 2026 are installed, a bare name
                    // should resolve against the version most likely to match the host.
                    var programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
                    var autodesk = Path.Combine(programData, "Autodesk");
                    if (Directory.Exists(autodesk))
                    {
                        foreach (var version in Directory.GetDirectories(autodesk, "RVT *")
                                                          .OrderByDescending(p => p, StringComparer.OrdinalIgnoreCase))
                        {
                            var libraries = Path.Combine(version, "Libraries");
                            if (Directory.Exists(libraries)) roots.Add(libraries);
                        }
                    }

                    roots.Add(Files.Root);

                    var documentFolder = DocumentFolder();
                    if (documentFolder != null) roots.Add(documentFolder);

                    return roots;
                }
            }

            /// <summary>
            /// Library <c>.rfa</c> files whose FULL PATH contains <paramref name="pattern"/>.
            /// <para>
            /// ⚠ <b>Why a search and not a guessed path.</b> The library is a deep tree with
            /// names that are not guessable — <c>Structural Framing\Steel\SHS-Square Hollow
            /// Sections.rfa</c> is one spelling among several, and two plausible guesses in a row
            /// were simply wrong (measured 2026-12-11: "UC-Universal Columns-Column.rfa" and
            /// "UB-Universal Beams.rfa" do not exist). A search turns a wrong guess into a list
            /// instead of an exception.
            /// </para>
            /// </summary>
            /// <param name="pattern">
            /// Case-insensitive substring of the path — a section name (<c>"SHS"</c>), a category
            /// (<c>"Structural Columns"</c>), or a folder fragment (<c>@"Plumbing\Fixtures"</c>).
            /// Null or empty returns the first <paramref name="max"/> files found.
            /// </param>
            /// <param name="max">Cap on results. Default 60; a whole library is thousands.</param>
            public static string[] Find(string? pattern = null, int max = 60)
            {
                if (max <= 0) max = 60;

                var hits = new List<string>();
                foreach (var root in Roots)
                {
                    if (!Directory.Exists(root)) continue;

                    string[] files;
                    try { files = Directory.GetFiles(root, "*.rfa", SearchOption.AllDirectories); }
                    catch (Exception) { continue; }   // an unreadable subfolder is not a failure

                    foreach (var file in files)
                    {
                        if (!string.IsNullOrEmpty(pattern) &&
                            file.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (hits.Contains(file, StringComparer.OrdinalIgnoreCase)) continue;

                        hits.Add(file);
                        if (hits.Count >= max) return hits.ToArray();
                    }
                }
                return hits.ToArray();
            }

            /// <summary>
            /// Loads a family and returns it — the ONLY way an agent script may reach
            /// <c>Document.LoadFamily</c>, which is refused by name on the REPL channel.
            ///
            /// <para>The transaction is opened here, not by the caller. That is not a
            /// convenience: <c>LoadFamily</c> outside a transaction returns <c>false</c> and
            /// looks exactly like a corrupt file. See the class remarks.</para>
            ///
            /// <para>A relative path is tried against each of <see cref="Roots"/> in order; an
            /// absolute path must fall inside one of them.</para>
            /// </summary>
            /// <returns>
            /// The loaded <see cref="Family"/>. When the document already holds an up-to-date
            /// copy, Revit reports <c>false</c> and hands back null — that is not an error, so
            /// the existing family is returned instead.
            /// </returns>
            /// <exception cref="FileNotFoundException">No such family file.</exception>
            /// <exception cref="UnauthorizedAccessException">The path is outside every allowed root.</exception>
            public static Family Load(string path)
            {
                var resolved = Resolve(path);
                if (!File.Exists(resolved))
                {
                    throw new FileNotFoundException($"Families: '{resolved}' does not exist.", resolved);
                }

                Family? family = null;
                var loaded = false;

                _ = Transact("Load family: " + Path.GetFileNameWithoutExtension(resolved), (Document d) =>
                {
                    loaded = d.LoadFamily(resolved, out family);
                });

                if (loaded && family != null) return family;

                // ⚠ Revit's own "already loaded" answer. The stem is the family name by
                //   convention in every Autodesk library, so this finds the copy that is there.
                var stem = Path.GetFileNameWithoutExtension(resolved);
                var existing = new FilteredElementCollector(Doc)
                    .OfClass(typeof(Family))
                    .Cast<Family>()
                    .FirstOrDefault(f => f.Name.Equals(stem, StringComparison.OrdinalIgnoreCase));
                if (existing != null) return existing;

                throw new InvalidOperationException(
                    $"Families: Revit declined to load '{resolved}' and the document holds no family"
                    + $" named '{stem}' either. The file may be from another Revit version.");
            }

            /// <summary>
            /// One type of a loaded family, by name.
            ///
            /// <para>⚠ A loaded family is not usable until a <see cref="FamilySymbol"/> is chosen
            /// and activated; <c>NewFamilyInstance</c> throws on an inactive symbol. This picks
            /// the symbol so the caller does not have to walk <c>GetFamilySymbolIds()</c>.</para>
            /// </summary>
            /// <param name="family">A family returned by <see cref="Load"/> (or already in the document).</param>
            /// <param name="typeName">
            /// Type name or any distinctive fragment — <c>"200 x 200 x 8"</c>, <c>"RHS 200*100*8"</c>.
            /// Null returns the first type.
            /// </param>
            /// <exception cref="InvalidOperationException">
            /// The family has no types, or none match — the message lists the types it does have.
            /// </exception>
            public static FamilySymbol Symbol(Family family, string? typeName = null)
            {
                if (family == null) throw new ArgumentNullException(nameof(family));

                var symbols = family.GetFamilySymbolIds()
                    .Select(id => Doc.GetElement(id))
                    .OfType<FamilySymbol>()
                    .ToList();

                if (symbols.Count == 0)
                {
                    throw new InvalidOperationException($"Families: '{family.Name}' has no types.");
                }

                if (string.IsNullOrWhiteSpace(typeName)) return symbols[0];

                var hit = symbols.FirstOrDefault(s => s.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase))
                       ?? symbols.FirstOrDefault(s => s.Name.IndexOf(typeName!, StringComparison.OrdinalIgnoreCase) >= 0);

                if (hit == null)
                {
                    throw new InvalidOperationException(
                        $"Families: '{family.Name}' has no type matching '{typeName}'."
                        + $" Types: {string.Join(", ", symbols.Select(s => s.Name))}");
                }
                return hit;
            }

            /// <summary>
            /// Canonicalises <paramref name="path"/> and proves it is inside one of
            /// <see cref="Roots"/> — the runtime half of the guard.
            /// </summary>
            /// <exception cref="ArgumentException">The path is blank or malformed.</exception>
            /// <exception cref="UnauthorizedAccessException">The path leaves every allowed root.</exception>
            /// <exception cref="FileNotFoundException">A relative path matched nothing.</exception>
            public static string Resolve(string path)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    throw new ArgumentException("Families: a path is required.", nameof(path));
                }

                var roots = Roots;

                if (Path.IsPathRooted(path))
                {
                    foreach (var root in roots)
                    {
                        try { return Files.ResolveIn(path, root, confine: true); }
                        catch (UnauthorizedAccessException) { /* try the next root */ }
                    }

                    throw new UnauthorizedAccessException(
                        $"Families: '{path}' is outside every family library. Allowed roots: "
                        + string.Join("; ", roots));
                }

                foreach (var root in roots)
                {
                    var candidate = Path.Combine(root, path);
                    if (File.Exists(candidate)) return Files.ResolveIn(candidate, root, confine: true);
                }

                throw new FileNotFoundException(
                    $"Families: no family file named '{path}' under any library root. Allowed roots: "
                    + string.Join("; ", roots) + ". Use Families.Find(\"<part of the name>\") to list them.");
            }

            /// <summary>The folder the open document lives in, or null for an unsaved document.</summary>
            private static string? DocumentFolder()
            {
                var doc = ExecutionGlobals.Current.Value?.Doc;
                var path = doc?.PathName;
                if (string.IsNullOrWhiteSpace(path)) return null;

                var folder = Path.GetDirectoryName(path);
                return !string.IsNullOrEmpty(folder) && Directory.Exists(folder) ? folder : null;
            }
        }
    }
}
