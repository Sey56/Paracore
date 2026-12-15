using Autodesk.Revit.DB;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Image export — render a Revit view to a raster file so a script, or an AI agent
    /// driving the REPL, can LOOK at what it built.
    /// <para>
    /// ⚠ <b>This is a SHARED (non-Pro) capability.</b> It uses only
    /// <see cref="Autodesk.Revit.DB"/> — no Pro-only service — so it is present in the free
    /// build and the Pro build alike. Do not introduce a Pro dependency here; a free
    /// capability folded into a Pro file cannot be synced later (MASTER_SYSTEM_SPEC.md §4).
    /// </para>
    /// </summary>
    public static partial class ScriptApi
    {
        /// <summary>
        /// Exports a view to an image file and returns the path that was <b>actually written</b>.
        /// <para>
        /// <b>Why it returns a path instead of nothing:</b> Revit does not write the file you ask
        /// for. It appends the view identity to the base name and may switch the extension —
        /// a 3D or shaded view is written as <c>.jpg</c> regardless of the requested
        /// <see cref="ImageFileType"/>. Asking for <c>C:\tmp\shot</c> on the default 3D view
        /// produces <c>C:\tmp\shot - 3D View - {3D}.jpg</c>. The real file is therefore located
        /// by <b>prefix</b>, newest match, and its path is what this returns.
        /// </para>
        /// <para>
        /// No transaction is required <i>by the caller</i> — an export does not modify the model.
        /// (This method does open one internally when it suppresses annotation, and rolls it back
        /// before returning, so the caller sees no change and no undo entry.) If you create
        /// geometry and then export in the same script, the transaction commit has already
        /// regenerated the view, so no explicit <c>Doc.Regenerate()</c> is needed.
        /// </para>
        /// <para>
        /// ⚠⚠ <b>Annotation is hidden for the duration of the export.</b> Revit's image export
        /// does <b>not</b> clip annotation to the view — a level's datum line and head, a grid
        /// bubble, an elevation or section mark are all drawn wherever they sit, even far outside
        /// the model. Because the export fits the <b>whole</b> extent (annotation included) to the
        /// page, those items shrink the subject: a plan with elevation markers off to the side
        /// renders the building into a fraction of the frame. Hiding the <b>whole</b>
        /// `CategoryType.Annotation` set is the fix, and it has to be the whole set —
        /// hiding only levels and grids was measured to make the aspect error <i>worse</i>, because
        /// the item reaching outside was an elevation mark. See
        /// <see cref="HideAnnotationCategories"/> for the measured proof.
        /// </para>
        /// </summary>
        /// <param name="path">
        /// Target file path. Supply it <b>without</b> an extension (Revit chooses one), e.g.
        /// <c>@"C:\tmp\elevation"</c>. The directory is created if it does not exist.
        /// </param>
        /// <param name="viewName">
        /// Name of the view to export. <c>null</c> (the default) exports the active view.
        /// Prefer <see cref="ExportView"/> with <c>kind</c> ("3D", "FloorPlan", "Section", …)
        /// or <c>viewId</c> — names are whatever the user typed.
        /// </param>
        /// <param name="pixelSize">Longest-edge pixel size. Default 1200.</param>
        /// <param name="hideAnnotation">
        /// When <c>true</c> (the default), every annotation category is hidden on the view for the
        /// duration of the export and restored afterwards, so the picture frames the <b>model</b>
        /// rather than the annotation around it. Pass <c>false</c> only when you specifically want
        /// the level/grid tags in the image.
        /// </param>
        /// <returns>The full path of the image file that was written.</returns>
        /// <exception cref="System.ArgumentException">The path is null or blank.</exception>
        /// <exception cref="System.InvalidOperationException">
        /// The named view does not exist, is a view template, or Revit reported success but
        /// wrote no file.
        /// </exception>
        /// <example>
        /// <code>
        /// // Active view, default size, annotation suppressed
        /// var shot = ExportImage(@"C:\tmp\current");
        /// Println($"wrote {shot}");
        ///
        /// // A named view
        /// var elev = ExportImage(@"C:\tmp\north-elev", "North Elevation", 2000);
        /// </code>
        /// </example>
        public static string ExportImage(string path, string? viewName = null, int pixelSize = 1200,
                                         bool hideAnnotation = true)
            => ExportView(path, pixelSize, hideAnnotation, viewName: viewName);

        /// <summary>
        /// Exports a view to an image by <b>view KIND</b> rather than by name — the view names in
        /// a project are whatever the user last typed, but the Revit API class is fixed.
        /// <para>
        /// <c>kind</c> is the Revit class name, case-insensitive and with or without the "View"
        /// prefix: <c>3D</c>/<c>ThreeD</c>, <c>FloorPlan</c>, <c>CeilingPlan</c>, <c>Section</c>,
        /// <c>Elevation</c>, <c>AreaPlan</c>, <c>Drafting</c>, <c>Sheet</c>/<c>DrawingSheet</c>,
        /// <c>Walkthrough</c>, <c>Rendering</c>, <c>Legend</c>, <c>Schedule</c>. A kind that
        /// matches more than one view is refused with the candidates listed (pass the exact
        /// name to choose one) — it never silently exports "the first" plan.
        /// </para>
        /// <para>
        /// <c>viewName</c> is still accepted (the original signature): a name, or "Name (ViewType)".
        /// <c>viewId</c> (an <see cref="ElementId"/> or its integer value) picks one exact view.
        /// </para>
        /// </summary>
        public static string ExportView(string path, int pixelSize = 1200, bool hideAnnotation = true,
                                        string? kind = null, string? viewName = null, object? viewId = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("ExportView: a target path is required.", nameof(path));
            }

            // ⚠⚠ THE IMAGE IS WRITTEN BY REVIT, NOT BY THIS METHOD. Refusing `System.IO` on the
            //   agent channel therefore does NOT stop an export from landing anywhere the caller
            //   names — this is a file primitive wearing a Revit hat, and it was the last
            //   unconfined write route left once the façade existed. On the confined channel the
            //   target is routed through the same guard as `ScriptApi.Files`, so an agent export
            //   lands inside the workspace and nowhere else. A gallery tool (confinement off)
            //   keeps writing wherever it always did.
            if (ExecutionGlobals.Current.Value?.ConfineFileAccess ?? false)
            {
                path = Files.Resolve(path);
            }

            View? view = null;
            var allViews = new FilteredElementCollector(Doc)
                .OfClass(typeof(View))
                .Cast<View>()
                .Where(v => !v.IsTemplate)
                .ToList();
            if (viewId != null)
            {
                // By id — the one unambiguous handle. Accepts an ElementId or a plain int/long.
                ElementId eid = viewId is ElementId e ? e : new ElementId(Convert.ToInt64(viewId));
                view = allViews.FirstOrDefault(v => v.Id == eid)
                       ?? throw new InvalidOperationException(
                           $"ExportView: no exportable view has id {eid}. Pass a view name, or a view kind such as '3D', 'FloorPlan', 'Elevation', 'Section', 'Sheet'.");
            }
            else if (!string.IsNullOrWhiteSpace(kind))
            {
                // ⚠ BY CLASS, NOT BY NAME (2026-12-15). The user renames views freely ("South
                //   Facade", "A-101", "My 3D") — the name is not a contract, the Revit API class
                //   is. `kind` names the class family, so it works whatever the views are called.
                //   ViewType is the API's own classification of the view class (ViewPlan →
                //   FloorPlan/CeilingPlan/AreaPlan, ViewSection → Section, View3D → ThreeD,
                //   ViewSheet → DrawingSheet, …).
                var __viewMatches = allViews.Where(v => MatchesViewKind(v, kind)).ToList();
                if (__viewMatches.Count == 0)
                {
                    var have = allViews.Select(v => KindName(v.ViewType)).Distinct()
                                       .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
                    throw new InvalidOperationException(
                        $"ExportView: no view of kind '{kind}'. Kinds in this document: {string.Join(", ", have)}.");
                }
                if (__viewMatches.Count > 1)
                {
                    // Several views of one kind (a building has many plans) — never guess. List
                    // them so the caller can pick one by name (or id).
                    var shown = __viewMatches.Take(12).Select(v => "'" + v.Name + "'").ToList();
                    throw new InvalidOperationException(
                        $"ExportView: {__viewMatches.Count} views are of kind '{kind}': {string.Join(", ", shown)}"
                        + (__viewMatches.Count > 12 ? " …" : "")
                        + ". Pass the exact name, or viewId, to choose one.");
                }
                view = __viewMatches[0];
            }
            else if (string.IsNullOrWhiteSpace(viewName))
            {
                view = Doc.ActiveView;
            }
            else
            {
                var wanted = viewName.Trim();
                // ⚠ A VIEW NAME IS NOT UNIQUE. "02 - Ground Floor Plan" can be both a Floor Plan
                //   and a Ceiling Plan; FirstOrDefault silently exported whichever came first.
                //   Match the full "Name (ViewType)" form first (the form the hint below lists),
                //   then the bare name — and REFUSE an ambiguous bare name instead of guessing.
                var matches = allViews
                    .Where(v => (v.Name + " (" + v.ViewType + ")").Equals(wanted, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (matches.Count == 0)
                {
                    matches = allViews.Where(v => v.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                }
                if (matches.Count > 1)
                {
                    var candidates = string.Join(", ", matches.Select(v => "'" + v.Name + " (" + v.ViewType + ")'"));
                    throw new InvalidOperationException(
                        $"ExportView: {matches.Count} views are named '{wanted}'. Pass the name with its type to choose one: {candidates}.");
                }
                view = matches.FirstOrDefault();
            }

            if (view == null)
            {
                // ⚠⚠ SHOW THE TYPE, AND DEDUPE (2026-10-27). Revit allows two views to share a
                //   name across view TYPES — measured on TestModel.rvt: "Level 1" exists as both
                //   a FloorPlan and a CeilingPlan, and "Level 2" likewise. A name-only list
                //   therefore printed "Level 1" twice, which reads as a bug in this message when
                //   it is a fact about the model. The type is what tells them apart; Distinct()
                //   then collapses rows that are genuinely identical.
                //   ⚠ Still ambiguous: ExportImage resolves a name with FirstOrDefault, so with
                //   two views called "Level 1" it exports whichever comes first. Listing the type
                //   is what lets the caller notice.
                //
                // ⚠⚠ TWO MORE DEFECTS FIXED HERE 2026-10-28 (release review). The list was every
                //   non-template View, capped at ten:
                //     • it offered views that CANNOT be exported. Measured on TestModel.rvt,
                //       "Project View (ProjectBrowser)" and "System Browser (SystemBrowser)" were
                //       both listed — neither is a drawable view, so following the hint fails;
                //     • the cap of ten silently DROPPED "{3D}" — the very view the caller had
                //       just exported successfully — because ten other views sorted ahead of it.
                //       A truncated hint that does not SAY it is truncated reads as "your view is
                //       not in this document".
                //   ⇒ offer only drawable views, put the ACTIVE view first, and name what is not
                //   shown instead of dropping it in silence.
                static bool Exportable(View v)
                {
                    if (v == null || v.IsTemplate) return false;
                    switch (v.ViewType)
                    {
                        // `View` subclasses with no drawable geometry — ImageExportOptions
                        // cannot render them, so they must never appear as a suggestion.
                        case ViewType.ProjectBrowser:
                        case ViewType.SystemBrowser:
                        case ViewType.Internal:
                        case ViewType.Undefined:
                            return false;
                        default:
                            return true;
                    }
                }

                var activeId = Doc.ActiveView?.Id;
                // ⚠⚠ GROUP BY VIEW KIND, NOT A FLAT LIST (2026-12-15). View names are whatever
                //   the user typed ("A-101", "South Facade", "My 3D"), so a flat alphabetical
                //   list of the first 24 names hid the 3D view, the sections and most plans
                //   behind sheets and schedules. The Revit class is the stable fact: list the
                //   views BY KIND, the active view first, and say how to export one by kind.
                var exportable = new FilteredElementCollector(Doc)
                    .OfClass(typeof(View))
                    .Cast<View>()
                    .Where(Exportable)
                    .ToList();
                var ordered = exportable
                    .OrderBy(v => activeId != null && v.Id == activeId ? 0 : 1)
                    .ThenBy(v => v.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                const int showMax = 24;
                var shown = ordered.Take(showMax)
                                   .Select(v => v.Name + " (" + v.ViewType + ")")
                                   .Distinct()
                                   .ToList();
                // ⚠ Count against what was actually CONSIDERED, not against `shown.Count` —
                //   Distinct() can drop rows, and deriving `hidden` from the deduped list would
                //   then report more views missing than there are.
                var hidden = ordered.Count - Math.Min(ordered.Count, showMax);

                var kindLines = new List<string>();
                foreach (var g in exportable.GroupBy(v => KindName(v.ViewType)).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                {
                    var names = g.Select(v => "'" + v.Name + "'").Distinct().Take(6).ToList();
                    var distinctCount = g.Select(v => v.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count();
                    kindLines.Add($"{g.Key} ({distinctCount}): {string.Join(", ", names)}" + (distinctCount > 6 ? " …" : ""));
                }

                var hint = (kindLines.Count > 0
                    ? " Views by kind — " + string.Join("; ", kindLines) + "."
                        + " Export by KIND whatever the views are called: ExportView(path, kind: \"3D\") / \"FloorPlan\" / \"CeilingPlan\" / \"Section\" / \"AreaPlan\" / \"Sheet\" (or pass a viewId)."
                    : " This document has no exportable views.")
                    + (shown.Count > 0
                        ? $" First {shown.Count} views: {string.Join(", ", shown)}."
                            + (hidden > 0 ? $" … and {hidden} more not shown." : "")
                            + " A view name is matched case-insensitively; when one name exists in two kinds pass 'Name (ViewType)'."
                        : "");

                throw new InvalidOperationException(
                    $"ExportImage: no view named '{viewName}' in this document.{hint}");
            }

            if (view.IsTemplate)
            {
                throw new InvalidOperationException(
                    $"ExportImage: '{view.Name}' is a view template and cannot be exported.");
            }

            var directory = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(directory))
            {
                directory = Directory.GetCurrentDirectory();
            }
            Directory.CreateDirectory(directory);

            // ⚠⚠ REVIT STRIPS AN EXTENSION YOU PASS AND APPENDS ITS OWN.
            //   Ask for `C:\tmp\shot.png` and Revit writes `shot - 3D View - {3D}.png` — the base
            //   it used is `shot`, NOT `shot.png`. The lookup further down searches by PREFIX, so
            //   `shot.png*` matched nothing, this method threw "Revit reported success but wrote
            //   no file", and the caller was left BLIND with a perfectly good image on disk.
            //   That is the one failure an agent cannot diagnose: it is told the export failed
            //   when the picture exists — measured 2026-10-27, `pc-export-test.png` was on disk
            //   while the call reported no file.
            //   Fix: normalise to the STEM ourselves, so the path handed to Revit and the prefix
            //   searched for are the same string, whatever extension the caller typed.
            var baseName = Path.GetFileName(path);
            var stem = Path.GetFileNameWithoutExtension(baseName);
            if (string.IsNullOrEmpty(stem)) stem = baseName;
            var extensionless = Path.GetFileNameWithoutExtension(baseName);
            if (string.IsNullOrEmpty(extensionless)) extensionless = stem;

            var exportPath = Path.Combine(directory, stem);

            var options = new ImageExportOptions
            {
                FilePath = exportPath,
                ZoomType = ZoomFitType.FitToPage,
                FitDirection = FitDirectionType.Horizontal,
                PixelSize = pixelSize,
                ImageResolution = ImageResolution.DPI_150,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ExportRange = ExportRange.SetOfViews,
            };
            options.SetViewsAndSheets(new List<ElementId> { view.Id });

            // ⚠⚠ SUPPRESS ANNOTATION, EXPORT, RESTORE — the picture must be the MODEL.
            // A TransactionGroup is used rather than a pair of transactions so the rollback
            // restores every category's visibility in ONE step and leaves NO undo entry: the
            // user's view is exactly as they left it. The group is closed in `finally`, so a
            // failed export cannot strand the view with its annotation hidden.
            TransactionGroup? annotationGroup = null;
            var annotationSuppressed = false;
            var lockedCategories = 0;
            try
            {
                if (hideAnnotation && SupportsCategoryVisibility(view))
                {
                    annotationGroup = new TransactionGroup(Doc, "ExportImage: suppress annotation");
                    annotationGroup.Start();

                    using (var hide = new Transaction(Doc, "Hide annotation for export"))
                    {
                        hide.Start();
                        HideAnnotationCategories(Doc, view, out lockedCategories);
                        // Commit regenerates the view, so no explicit Doc.Regenerate() is
                        // needed here — and Regenerate() outside a transaction is the trap
                        // that produced "Modification of the document is forbidden".
                        hide.Commit();
                    }
                    annotationSuppressed = true;
                    if (lockedCategories > 0)
                    {
                        // ⚠ SILENTLY-IGNORED HIDING IS A LIE. A view template that controls
                        //   category visibility overrides SetCategoryHidden, so the picture still
                        //   carries grids, dimensions and markers while the caller believes they
                        //   were suppressed. Say so instead of returning a clean-looking success.
                        try
                        {
                            ScriptApi.Println($"WARNING: {lockedCategories} annotation categories stay visible on view '{view.Name}' — its view template locks visibility, so the picture may still show dimensions, tags or markers.");
                        }
                        catch { /* no script context — the picture is still valid */ }
                    }
                }

                Doc.ExportImage(options);
            }
            finally
            {
                if (annotationSuppressed && annotationGroup != null)
                {
                    try { annotationGroup.RollBack(); } catch { /* restore is best-effort */ }
                }
            }

            // ⚠ Find by PREFIX, newest match. Revit appends " - <view name>" to the base and may
            // change the extension, so the exact path passed in is NOT the file that exists.
            // ⚠ TWO prefixes, because the stem we derived is not always the stem Revit used: a
            //   caller who passed `shot.v2` keeps that dot in `stem`, while Revit strips the whole
            //   extension. Searching both costs one extra directory scan and removes the last way
            //   this can report "no file" while the file sits right there.
            var prefixes = stem == extensionless ? new[] { stem } : new[] { stem, extensionless };

            // ⚠⚠ SAME STEM IN ONE FOLDER = THE WRONG PICTURE (2026-12-15). Revit names the
            //   file `<stem> - <view name>.<ext>`. A caller exporting `{3D}` and then a plan to
            //   the SAME base (`C://tmp//shot`) got the 3D image back a second time: the prefix
            //   scan picked the newest match of `shot*`, which was the 3D file. Narrow the
            //   match to the view actually exported first (the view name is in the file name);
            //   only fall back to the bare prefix when Revit did not put the name in the file.
            var safeName = string.Join("_", view.Name.Split(Path.GetInvalidFileNameChars()));
            var written = prefixes
                .SelectMany(prefix => Directory.GetFiles(directory, prefix + "*"))
                .Where(f => Path.GetFileName(f).IndexOf(safeName, StringComparison.OrdinalIgnoreCase) >= 0)
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault()
                ?? prefixes
                    .SelectMany(prefix => Directory.GetFiles(directory, prefix + "*"))
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();

            if (written == null)
            {
                // ⚠ NEVER report "wrote no file" without saying what IS there. The whole cost of
                //   this bug was an agent told the export failed while the image existed.
                var present = Directory.GetFiles(directory)
                    .Select(f => Path.GetFileName(f))
                    .Where(n => n != null &&
                                n.StartsWith(extensionless, StringComparison.OrdinalIgnoreCase))
                    .Take(5)
                    .ToList();

                var found = present.Count > 0
                    ? " Files starting with that name DO exist: " + string.Join(", ", present) + "."
                    : string.Empty;

                throw new InvalidOperationException(
                    $"ExportImage: Revit reported success but wrote no file matching " +
                    $"'{stem}*' in '{directory}'.{found}");
            }

            return written;
        }

        /// <summary>The Revit API class name of a view kind, for error messages.</summary>
        private static string KindName(ViewType vt) => vt.ToString();

        /// <summary>
        /// True when the view's API class matches a kind name — case-insensitive, with or
        /// without the "View" prefix. Accepts both the ViewType value ("ThreeD", "FloorPlan")
        /// and the friendly form ("3D", "Elevation", "Sheet").
        /// </summary>
        private static bool MatchesViewKind(View v, string kind)
        {
            var k = (kind ?? "").Trim();
            if (k.Length == 0) return false;
            if (k.StartsWith("View", StringComparison.OrdinalIgnoreCase)) k = k.Substring(4);
            // "3D" is the Project Browser's label for a View3D; Revit's enum says "ThreeD".
            if (k.Equals("3D", StringComparison.OrdinalIgnoreCase)) k = "ThreeD";
            // A Sheet is a ViewSheet (ViewType.DrawingSheet).
            if (k.Equals("Sheet", StringComparison.OrdinalIgnoreCase)) k = "DrawingSheet";
            // Elevation and Section are both ViewSection subclasses; ViewType classifies both
            // as "Section" (there is no ViewType.Elevation).
            if (k.Equals("Elevation", StringComparison.OrdinalIgnoreCase)) k = "Section";
            // A Schedule is a ViewSchedule (ViewType.Schedule or ScheduleSheetInstance etc.).
            return v.ViewType.ToString().Equals(k, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// True for the view kinds that carry a hideable annotation layer — plans, elevations,
        /// sections and 3D views. Sheets, schedules and legends are excluded: hiding their
        /// annotation would erase the drawing itself.
        /// </summary>
        private static bool SupportsCategoryVisibility(View view)
            => view is View3D || view is ViewPlan || view is ViewSection;

        /// <summary>
        /// Hides EVERY `CategoryType.Annotation` category in <paramref name="view"/>.
        ///
        /// ⚠⚠ WHY THE WHOLE SET, NOT A CHOSEN FEW. Revit's image export does not clip
        /// annotation to the view, so anything — a level head, a grid bubble, an elevation
        /// mark — that sits beyond the model is still rendered, and because the export fits
        /// the whole extent to the page it shrinks the subject.
        ///
        /// ⚠⚠ MEASURED, on a live Revit 2025 export of a section with a fixed
        /// 1.376 × 3.058 m crop (aspect 0.450), four exports of the SAME view:
        ///   nothing hidden ................ 1200 × 427   aspect 2.810
        ///   Levels + Grids hidden ......... 1200 × 314   aspect 3.822
        ///   ALL annotation hidden ......... 1200 × 2666  aspect 0.450  ← = the crop
        /// Hiding levels and grids ALONE made it worse — they were contributing height that
        /// the overflowing item's width was then fitted against. The overflowing item was an
        /// ELEVATION MARK. Nothing about a mark is special; any annotation can overflow.
        /// (Proven again across six previously-broken rows: 6 for 6, exact aspect.)
        ///
        /// ⚠ <c>SetCategoryHidden</c> takes a <b>CATEGORY's ElementId</b>, not the
        /// <c>BuiltInCategory</c> enum (CS1503). <c>Settings.Categories</c> yields the
        /// document's own ids, so nothing here encodes Revit's numbering by hand.
        ///
        /// ⚠ MEASURED LIVE: a view template does NOT silently ignore SetCategoryHidden —
        ///   it throws "Category cannot be hidden" for EVERY annotation category, while a
        ///   view without a template hides 39/40 of them. Counting only a read-back mismatch
        ///   therefore missed the whole failure and exported a picture with dimensions in it,
        ///   described as clean. A template-controlled view counts every refusal.
        ///   A category with no per-view control (e.g. Rebar Set Toggle) throws even on an
        ///   untemplated view; that is NOT a template lock and must not raise a false warning.
        /// </summary>
        private static int HideAnnotationCategories(Document doc, View view, out int locked)
        {
            var hidden = 0;
            locked = 0;
            var templateControlled = view.ViewTemplateId != null && view.ViewTemplateId.Value != -1;
            foreach (Category category in doc.Settings.Categories)
            {
                try
                {
                    if (category.CategoryType != CategoryType.Annotation) continue;
                    view.SetCategoryHidden(category.Id, true);
                    hidden++;
                    try { if (!view.GetCategoryHidden(category.Id)) locked++; } catch { }
                }
                catch
                {
                    // ⚠ Only a category whose visibility the VIEW can control counts as a
                    //   template lock. A few annotation categories (e.g. Rebar Set Toggle)
                    //   throw for every view, template or not, because they have no per-view
                    //   visibility at all. Counting those inflated the warning to 225 on a
                    //   plan where only ~39 categories were genuinely locked. A successful
                    //   read-back proves the category is per-view controllable.
                    if (templateControlled)
                    {
                        bool controllable = false;
                        try { _ = view.GetCategoryHidden(category.Id); controllable = true; } catch { }
                        if (controllable) locked++;
                    }
                }
            }
            return hidden;
        }
    }
}
