using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Collection-level UI commands — Select, Zoom, Isolate, Hide, Unhide, Delete.
    /// </summary>
    public static partial class CollectionExtensions
    {
        /// <summary>
        /// Deletes all elements in the collection in a single transaction.
        /// Skips Pinned elements and Curtain Panels.
        /// </summary>
        public static IEnumerable<T> Delete<T>(this IEnumerable<T> elements)
            where T : Element
        {
            var list = elements.ToList();
            if (!list.Any()) { ExecutionGlobals.TrackPipeline(0); return elements; }

            var doc = list.First().Document;
            var deleted = 0;
            var skipped = 0;
            var pinned = 0;
            var failures = new List<string>();
            void Action()
            {
                foreach (var e in list)
                {
                    if (e == null || !e.IsValidObject || e.Id == ElementId.InvalidElementId) { skipped++; continue; }
                    if (e.Pinned) { pinned++; skipped++; continue; }
                    if (e is Panel) { skipped++; continue; }

                    if (e is FamilyInstance fi)
                    {
                        if (fi.Host is Wall hostWall && hostWall.WallType.Kind == WallKind.Curtain)
                        { skipped++; continue; }
                    }

                    try { doc.Delete(e.Id); deleted++; }
                    catch (Exception ex)
                    {
                        // ⚠ NEVER SWALLOW. An empty catch here made a bulk delete that failed for
                        //   every element commit an unchanged transaction and read as success —
                        //   text notes did exactly that. Record the reason and report it.
                        if (failures.Count < 5) failures.Add($"#{e.Id}: {ex.Message}");
                    }
                }
            }
            try
            {
                if (doc.IsModifiable) Action();
                else _ = Tx.Transact(doc, "Delete Elements", Action);
                ExecutionGlobals.TrackPipeline(-3);
            }
            catch { ExecutionGlobals.TrackPipeline(-4); throw; }

            try
            {
                if (deleted == 0 && failures.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Delete failed for all {list.Count} element(s): {string.Join("; ", failures)}");
                }
                if (failures.Count > 0)
                    ScriptApi.Println($"Delete: {deleted} deleted, failures: {string.Join("; ", failures)}");
                else if (deleted == 0 && skipped > 0)
                    ScriptApi.Println($"Delete: nothing deleted — all {skipped} element(s) were skipped ({pinned} pinned). Pinned elements are not deleted; unpin them first (e.Pinned = false inside Transact, then .Delete()).");
            }
            catch (InvalidOperationException) { throw; }
            catch { /* Println needs a script context; the deletion itself succeeded */ }
            return elements;
        }

        /// <summary>
        /// Selects the collection in the Revit UI and zooms to them.
        /// </summary>
        public static IEnumerable<T> Select<T>(this IEnumerable<T> elements)
            where T : Element
        {
            var list = elements.ToList();
            if (list.Any())
            {
                var doc = list.First().Document;
                var uidoc = new UIApplication(doc.Application).ActiveUIDocument;
                if (uidoc != null) uidoc.Selection.SetElementIds(list.Select(e => e.Id).ToList());
            }
            ExecutionGlobals.TrackPipeline(list.Count);
            return list;
        }

        /// <summary>
        /// Zooms the active view to fit the collection.
        /// </summary>
        public static IEnumerable<T> Zoom<T>(this IEnumerable<T> elements)
            where T : Element
        {
            var list = elements.ToList();
            if (list.Any())
            {
                var doc = list.First().Document;
                var uidoc = new UIApplication(doc.Application).ActiveUIDocument;
                if (uidoc != null) uidoc.ShowElements(list.Select(e => e.Id).ToList());
            }
            ExecutionGlobals.TrackPipeline(list.Count);
            return list;
        }

        /// <summary>
        /// Temporarily isolates the collection in the active view.
        /// </summary>
        public static IEnumerable<T> Isolate<T>(this IEnumerable<T> elements)
            where T : Element
        {
            var list = elements.ToList();
            if (list.Any())
            {
                var doc = list.First().Document;
                var view = doc.ActiveView;
                if (view != null && view.CanEnableTemporaryViewPropertiesMode())
                {
                    void Action() => view.IsolateElementsTemporary(list.Select(e => e.Id).ToList());
                    try
                    {
                        if (doc.IsModifiable) Action();
                        else _ = Tx.Transact(doc, "Isolate Elements", Action);
                        ExecutionGlobals.TrackPipeline(-3);
                    }
                    catch { ExecutionGlobals.TrackPipeline(-4); throw; }
                }
            }
            ExecutionGlobals.TrackPipeline(list.Count);
            return list;
        }

        /// <summary>
        /// Hides the collection in the active view.
        /// </summary>
        public static IEnumerable<T> Hide<T>(this IEnumerable<T> elements)
            where T : Element
        {
            var list = elements.ToList();
            if (list.Any())
            {
                var view = list.First().Document.ActiveView;
                if (view != null)
                {
                    var hideable = list.Where(e => e.CanBeHidden(view)).Select(e => e.Id).ToList();
                    if (hideable.Any())
                    {
                        var doc = view.Document;
                        void Action() => view.HideElements(hideable);
                        try
                        {
                            if (doc.IsModifiable) Action();
                            else _ = Tx.Transact(doc, "Hide Elements", Action);
                            ExecutionGlobals.TrackPipeline(-3);
                        }
                        catch { ExecutionGlobals.TrackPipeline(-4); throw; }
                    }
                }
            }
            ExecutionGlobals.TrackPipeline(list.Count);
            return list;
        }

        /// <summary>
        /// Unhides the collection in the active view.
        /// </summary>
        public static IEnumerable<T> Unhide<T>(this IEnumerable<T> elements)
            where T : Element
        {
            var list = elements.ToList();
            if (list.Any())
            {
                var view = list.First().Document.ActiveView;
                if (view != null)
                {
                    var doc = view.Document;
                    void Action() => view.UnhideElements(list.Select(e => e.Id).ToList());
                    try
                    {
                        if (doc.IsModifiable) Action();
                        else _ = Tx.Transact(doc, "Unhide Elements", Action);
                        ExecutionGlobals.TrackPipeline(-3);
                    }
                    catch { ExecutionGlobals.TrackPipeline(-4); throw; }
                }
            }
            ExecutionGlobals.TrackPipeline(list.Count);
            return list;
        }
    }
}
