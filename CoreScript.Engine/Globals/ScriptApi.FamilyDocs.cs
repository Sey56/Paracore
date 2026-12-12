using Autodesk.Revit.DB;
using System;
using System.IO;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Open, edit and save a family document (<c>.rfa</c>) at a path inside the
    /// WRITABLE allowlist.
    ///
    /// <para><b>Why a separate door from <see cref="ScriptApi.Families"/>.</b> That class
    /// loads a family INTO the active model from read-only library folders. This one opens
    /// the <c>.rfa</c> as its own document so its geometry can be changed and saved back.
    /// The two must not share roots: a Revit library or the project folder is fine to READ
    /// a family from, but only the folders in <see cref="Files.Roots"/> may be written.</para>
    ///
    /// <para><b>Why this exists instead of the raw Revit calls.</b> The REPL channel refuses
    /// <c>OpenDocumentFile</c>, <c>Save</c> and <c>SaveAs</c> by name — each is a file primitive
    /// wearing a Revit hat, and a snippet must not name an arbitrary path. Here the blocked
    /// call happens INSIDE engine code, which the symbol walk never scans, and only after
    /// <see cref="Files.Resolve"/> has proved the path sits in the allowlist at RUNTIME. A
    /// compile-time check cannot see a path VALUE; this is the sanctioned door, same pattern
    /// as <see cref="ScriptApi.Families"/> and <see cref="ScriptApi.ExportImage"/>.</para>
    ///
    /// <para><b>Consent.</b> There is deliberately no prompt per operation. The one-time
    /// session consent is the human gate; the allowlist is the boundary. Keep important
    /// files outside <see cref="Files.Roots"/>.</para>
    /// </summary>
    public static partial class ScriptApi
    {
        /// <summary>Family-document editing: open, save, save-as — all path-checked.</summary>
        public static class FamilyDocs
        {
            /// <summary>
            /// Opens an <c>.rfa</c> as its own document. The path must sit inside
            /// <see cref="Files.Roots"/>; a relative path resolves against the primary root.
            /// </summary>
            /// <exception cref="FileNotFoundException">No such file.</exception>
            /// <exception cref="UnauthorizedAccessException">The path is outside every allowed root.</exception>
            public static Document Open(string path)
            {
                var resolved = Files.Resolve(path);
                if (!File.Exists(resolved))
                    throw new FileNotFoundException($"FamilyDocs: '{resolved}' does not exist.", resolved);
                return UIApp.Application.OpenDocumentFile(resolved);
            }

            /// <summary>
            /// Saves a document previously opened through <see cref="Open"/>. The document's
            /// own path is re-checked, so a document opened by any other route cannot be saved
            /// through this door.
            /// </summary>
            /// <exception cref="UnauthorizedAccessException">The document path is outside every allowed root.</exception>
            public static void Save(Document familyDoc)
            {
                if (familyDoc == null) throw new ArgumentNullException(nameof(familyDoc));
                _ = Files.Resolve(familyDoc.PathName);
                familyDoc.Save();
            }

            /// <summary>
            /// Saves a document to a new path inside <see cref="Files.Roots"/>. Uses the
            /// explicit-path overload with overwrite enabled — never the no-argument form,
            /// which can open a dialog and defeat the no-per-operation-prompt rule.
            /// </summary>
            /// <exception cref="UnauthorizedAccessException">The target is outside every allowed root.</exception>
            public static void SaveAs(Document familyDoc, string path)
            {
                if (familyDoc == null) throw new ArgumentNullException(nameof(familyDoc));
                var resolved = Files.Resolve(path);
                var opts = new SaveAsOptions { OverwriteExistingFile = true };
                familyDoc.SaveAs(resolved, opts);
            }
        }
    }
}
