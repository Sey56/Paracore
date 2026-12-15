using Autodesk.Revit.DB;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Bulk parameter setters — SetParam with value, unit, and factory overloads.
    /// </summary>
    public static partial class CollectionExtensions
    {
        /// <summary>
        /// Sets a parameter on every element in the collection in a single transaction.
        /// </summary>
        public static IEnumerable<T> SetParam<T>(this IEnumerable<T> elements, string name, object value)
            where T : Element
        {
            var list = elements.ToList();
            // No elements is not an ACTION and not a FILTER — emit no pipeline number at all.
            if (!list.Any()) return list;
            var doc = list.First().Document;
            void Action() { foreach (var e in list) e.SetVal(name, value); }
            // Tx.Transact emits the single ✓/✗ mark — one per write, never one per element.
            if (doc.IsModifiable) Action();
            else _ = Tx.Transact(doc, $"Set {name}", Action);
            ExecutionGlobals.RecordAction("Set " + name, done: list.Count);
            return list;
        }

        /// <summary>
        /// Sets a parameter on every element, converting the value from the specified unit.
        /// </summary>
        public static IEnumerable<T> SetParam<T>(this IEnumerable<T> elements, string name, object value, string unit)
            where T : Element
        {
            var list = elements.ToList();
            // No elements is not an ACTION and not a FILTER — emit no pipeline number at all.
            if (!list.Any()) return list;
            var doc = list.First().Document;
            void Action() { foreach (var e in list) e.SetVal(name, value, unit); }
            // Tx.Transact emits the single ✓/✗ mark — one per write, never one per element.
            if (doc.IsModifiable) Action();
            else _ = Tx.Transact(doc, $"Set {name}", Action);
            ExecutionGlobals.RecordAction("Set " + name, done: list.Count);
            return list;
        }

        /// <summary>
        /// Sets a parameter on every element dynamically using a function.
        /// </summary>
        public static IEnumerable<T> SetParam<T>(this IEnumerable<T> elements, string name, Func<T, object> valueFactory)
            where T : Element
        {
            var list = elements.ToList();
            // No elements is not an ACTION and not a FILTER — emit no pipeline number at all.
            if (!list.Any()) return list;
            var doc = list.First().Document;
            void Action() { foreach (var e in list) e.SetVal(name, valueFactory(e)); }
            // Tx.Transact emits the single ✓/✗ mark — one per write, never one per element.
            if (doc.IsModifiable) Action();
            else _ = Tx.Transact(doc, $"Set {name}", Action);
            ExecutionGlobals.RecordAction("Set " + name, done: list.Count);
            return list;
        }

        /// <summary>
        /// Sets a parameter on every element dynamically using a function with the element index.
        /// </summary>
        public static IEnumerable<T> SetParam<T>(this IEnumerable<T> elements, string name, Func<T, int, object> valueFactory)
            where T : Element
        {
            var list = elements.ToList();
            // No elements is not an ACTION and not a FILTER — emit no pipeline number at all.
            if (!list.Any()) return list;
            var doc = list.First().Document;
            void Action()
            {
                for (int idx = 0; idx < list.Count; idx++)
                {
                    var e = list[idx];
                    e.SetVal(name, valueFactory(e, idx));
                }
            }
            // Tx.Transact emits the single ✓/✗ mark — one per write, never one per element.
            if (doc.IsModifiable) Action();
            else _ = Tx.Transact(doc, $"Set {name}", Action);
            ExecutionGlobals.RecordAction("Set " + name, done: list.Count);
            return list;
        }

        // ── TYPE-LEVEL BULK SETTERS ──────────────────────────────────────

        /// <summary>
        /// Sets a type-level parameter across the unique ElementTypes in the collection in a single transaction.
        /// </summary>
        public static IEnumerable<T> SetTypeParam<T>(this IEnumerable<T> elements, string name, object value)
            where T : Element
        {
            var list = elements.ToList();
            // No elements is not an ACTION and not a FILTER — emit no pipeline number at all.
            if (!list.Any()) return list;
            var doc = list.First().Document;
            void Action()
            {
                var types = list.Select(e => e.GetElementType())
                                .Where(t => t != null)
                                .GroupBy(t => t.Id.Value)
                                .Select(g => g.First());

                foreach (var t in types)
                {
                    t.SetVal(name, value);
                }
            }
            // Tx.Transact emits the single ✓/✗ mark — one per write, never one per element.
            if (doc.IsModifiable) Action();
            else _ = Tx.Transact(doc, $"Set Type {name}", Action);
            ExecutionGlobals.RecordAction("Set type " + name, done: list.Count);
            return list;
        }

        /// <summary>
        /// Sets a type-level parameter with unit conversion across unique ElementTypes in the collection.
        /// </summary>
        public static IEnumerable<T> SetTypeParam<T>(this IEnumerable<T> elements, string name, object value, string unit)
            where T : Element
        {
            var list = elements.ToList();
            // No elements is not an ACTION and not a FILTER — emit no pipeline number at all.
            if (!list.Any()) return list;
            var doc = list.First().Document;
            void Action()
            {
                var types = list.Select(e => e.GetElementType())
                                .Where(t => t != null)
                                .GroupBy(t => t.Id.Value)
                                .Select(g => g.First());

                foreach (var t in types)
                {
                    t.SetVal(name, value, unit);
                }
            }
            // Tx.Transact emits the single ✓/✗ mark — one per write, never one per element.
            if (doc.IsModifiable) Action();
            else _ = Tx.Transact(doc, $"Set Type {name}", Action);
            ExecutionGlobals.RecordAction("Set type " + name, done: list.Count);
            return list;
        }
    }
}
