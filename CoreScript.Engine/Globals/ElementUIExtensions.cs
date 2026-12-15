using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Single-element UI commands — Select, Zoom, Isolate, Delete, Hide, Unhide.
    /// </summary>
    public static partial class ElementExtensions
    {
        public static Element Select(this Element e)
        {
            if (e == null) return e;
            var uidoc = new UIApplication(e.Document.Application).ActiveUIDocument;
            if (uidoc != null) uidoc.Selection.SetElementIds(new List<ElementId> { e.Id });
            return e;
        }

        public static Element Zoom(this Element e)
        {
            if (e == null) return e;
            var uidoc = new UIApplication(e.Document.Application).ActiveUIDocument;
            if (uidoc != null) uidoc.ShowElements(e);
            return e;
        }

        public static Element Isolate(this Element e)
        {
            if (e == null) return e;
            var view = e.Document.ActiveView;
            if (view != null && view.CanEnableTemporaryViewPropertiesMode())
            {
                void Action() => view.IsolateElementTemporary(e.Id);
                if (e.Document.IsModifiable) Action();
                else _ = Tx.Transact(e.Document, "Isolate Element", Action);
            }
            return e;
        }

        /// <summary>
        /// Deletes one element. ⚠ The SKIP RULE IS THE SAME AS THE BULK <c>.Delete()</c>
        /// (2026-12-15, live finding): a pinned element, a curtain-wall panel or a
        /// curtain-wall-hosted instance is NOT deleted, and the reason is printed. Before this
        /// the single call went straight to <c>Doc.Delete</c> and removed a pinned text note
        /// that the bulk path deliberately leaves alone — the same element behaved differently
        /// depending on whether it was wrapped in a list. Both paths also print a confirmation,
        /// so a delete is never silent.
        /// </summary>
        public static Element Delete(this Element e)
        {
            if (e == null || !e.IsValidObject) return e;
            var doc = e.Document;
            var id = e.Id;

            bool pinned = e.Pinned;
            bool panel = e is Panel;
            bool curtainHosted = e is FamilyInstance fi && fi.Host is Wall hostWall
                                 && hostWall.WallType.Kind == WallKind.Curtain;
            if (pinned || panel || curtainHosted)
            {
                // ⚠ RECORD, DO NOT PRINT (2026-12-15). Called from a loop this used to emit one
                //   line per element inside the enclosing transaction — 17 identical lines for
                //   one delete transaction. The host prints a single consolidated line outside
                //   the transaction (ExecutionGlobals.FlushActions).
                var reason = pinned
                    ? "pinned — unpin it FIRST IF Revit allows (e.Pinned = false inside Transact); text notes cannot be pinned/unpinned"
                    : panel
                        ? "panel — delete the curtain system or wall, not its panels"
                        : "curtain-wall hosted instance — delete its host instead";
                ExecutionGlobals.RecordAction("Delete", skipped: 1, reason: reason);
                return e;
            }

            var deleted = false;
            string? failure = null;
            void Action()
            {
                try { doc.Delete(id); deleted = true; }
                catch (Exception ex) { failure = ex.Message; }
            }
            if (doc.IsModifiable) Action();
            else _ = Tx.Transact(doc, "Delete Element", Action);

            if (deleted) ExecutionGlobals.RecordAction("Delete", done: 1);
            else ExecutionGlobals.RecordAction("Delete", failure: failure ?? "Revit refused the delete");
            return e;
        }

        public static Element Hide(this Element e)
        {
            var view = e.Document.ActiveView;
            if (view != null && e.CanBeHidden(view))
            {
                void Action() => view.HideElements(new List<ElementId> { e.Id });
                if (e.Document.IsModifiable) Action();
                else _ = Tx.Transact(e.Document, "Hide Element", Action);
            }
            return e;
        }

        public static Element Unhide(this Element e)
        {
            var view = e.Document.ActiveView;
            if (view != null)
            {
                void Action() => view.UnhideElements(new List<ElementId> { e.Id });
                if (e.Document.IsModifiable) Action();
                else _ = Tx.Transact(e.Document, "Unhide Element", Action);
            }
            return e;
        }
    }
}
