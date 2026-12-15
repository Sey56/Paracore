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
            // No elements is not an ACTION and not a FILTER — emit no pipeline number at all.
            if (!list.Any()) return elements;

            var doc = list.First().Document;
            var deleted = 0;
            var skipped = 0;
            var pinned = 0;
            var panels = 0;
            var curtainHosted = 0;
            var failures = new List<string>();
            void Action()
            {
                foreach (var e in list)
                {
                    if (e == null || !e.IsValidObject || e.Id == ElementId.InvalidElementId) { skipped++; continue; }
                    if (e.Pinned) { pinned++; skipped++; continue; }
                    if (e is Panel) { panels++; skipped++; continue; }

                    if (e is FamilyInstance fi)
                    {
                        if (fi.Host is Wall hostWall && hostWall.WallType.Kind == WallKind.Curtain)
                        { curtainHosted++; skipped++; continue; }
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
            // The ✓/✗ mark is emitted by Tx.Transact itself — ONE per transaction, never one
            // per element. This method only records WHAT happened for the host's single summary.
            if (doc.IsModifiable) Action();
            else _ = Tx.Transact(doc, "Delete Elements", Action);

            // ⚠ NAME THE REAL CAUSE (2026-12-15, live finding). Only suggest unpinning when
            //   something WAS pinned; a text note is never pinned and "unpin it" threw for it.
            var reasons = new List<string>();
            if (pinned > 0) reasons.Add(pinned + " pinned (unpin FIRST IF Revit allows; text notes cannot be pinned/unpinned)");
            if (panels > 0) reasons.Add(panels + " panel(s) — delete the curtain system or wall, not its panels");
            if (curtainHosted > 0) reasons.Add(curtainHosted + " curtain-wall hosted instance(s) — delete the host instead");
            int other = skipped - pinned - panels - curtainHosted;
            if (other > 0) reasons.Add(other + " other");
            string? failureText = failures.Count > 0
                ? string.Join("; ", failures)
                : null;
            ExecutionGlobals.RecordAction("Delete", done: deleted, skipped: skipped,
                failure: failureText, reason: reasons.Count > 0 ? string.Join(", ", reasons) : null);

            if (deleted == 0 && failures.Count > 0)
            {
                // A committed transaction that changed nothing emits no ✓ from Tx; make the
                // total failure visible as the one ✗ for this action.
                ExecutionGlobals.TrackPipeline(-4);
                throw new InvalidOperationException(
                    $"Delete failed for all {list.Count} element(s): {string.Join("; ", failures)}");
            }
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
            return list; // UI action — not a filter, no pipeline number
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
            return list; // UI action — not a filter, no pipeline number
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
                    // Tx.Transact emits the single ✓/✗ mark. No per-element text or count.
                    if (doc.IsModifiable) Action();
                    else _ = Tx.Transact(doc, "Isolate Elements", Action);
                }
            }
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
                        if (doc.IsModifiable) Action();
                        else _ = Tx.Transact(doc, "Hide Elements", Action);
                    }
                }
            }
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
                    if (doc.IsModifiable) Action();
                    else _ = Tx.Transact(doc, "Unhide Elements", Action);
                }
            }
            return list;
        }
    }
}
