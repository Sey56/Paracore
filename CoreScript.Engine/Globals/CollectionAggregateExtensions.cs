using Autodesk.Revit.DB;
using System;
using System.Collections.Generic;
using System.Linq;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Collection aggregation — SumParam, OrderByParam, GroupByParam, and helpers.
    /// </summary>
    public static partial class CollectionExtensions
    {
        /// <summary>
        /// Sums a numeric parameter across a typed collection.
        /// Unit is optional — when omitted, a sensible default is inferred
        /// from the parameter name (Volume→m3, Area→m2, Length/Height→m, etc.).
        ///
        /// ⚠ EXACT BY DEFAULT (changed 2026-10-27, pre-release review round 2). This used to
        /// default to `decimals = 3`, so the returned DOUBLE was already rounded — the review
        /// measured a 95.2417 m² sum reported as 95.242. That is a display concern leaking into
        /// a value: the caller cannot tell a rounded total from a real one, and any arithmetic
        /// on it carries the error. Pass a `decimals` argument to round deliberately on the
        /// display helpers; since 2026-11-12 none of them round by default either.
        ///
        /// Sums raw internal values first, then converts once — no per-element rounding loss.
        /// </summary>
        public static UnitValue SumParam<T>(this IEnumerable<T> elements, string name, string unit = null, int decimals = -1)
            where T : Element
        {
            var src = elements as IList<T> ?? elements.ToList();
            _requireAnswerableName(src, name, "SumParam");

            // ⚠ UNIT RESOLUTION (2026-12-15). An explicit unit is used as given. With no unit
            //   the total is in the PROJECT's display unit for the parameter's spec — the same
            //   unit GetNum(name) shows — not a name-guessed metric unit. A sum of Areas in a
            //   project set to ft² must be ft², not m²; and a parameter the name heuristic does
            //   not recognise must not be silently treated as m³.
            var first = src.FirstOrDefault(e => e != null);
            string projectToken = ElementExtensions._projectUnitToken(first, name);
            string resolvedUnit = !string.IsNullOrEmpty(unit)
                ? unit
                : (!string.IsNullOrEmpty(projectToken) ? projectToken : InferUnit(name));
            // Sum raw internal values first, then convert once — no per-element rounding loss.
            // GetNumInternal keeps this arithmetic in feet regardless of the project's display
            // unit; a public GetNum would inject project units into the sum.
            var rawSum = src.Sum(e => e.GetNumInternal(name));
            return new UnitValue(rawSum.OutputUnit(resolvedUnit, decimals), resolvedUnit);
        }

        /// <summary>
        /// Infers a default metric unit from a parameter name.
        /// </summary>
        private static string InferUnit(string paramName)
        {
            var n = paramName.ToLowerInvariant();
            if (n.Contains("volume")) return "m3";
            if (n.Contains("area")) return "m2";
            if (n.Contains("length") || n.Contains("height")
                || n.Contains("width") || n.Contains("depth")
                || n.Contains("perimeter") || n.Contains("elevation"))
                return "m";
            if (n.Contains("thickness") || n.Contains("diameter")
                || n.Contains("radius") || n.Contains("sill"))
                return "mm";
            return "m3"; // fallback
        }

        /// <summary>
        /// Refuse an aggregation whose parameter name NOTHING in the set can answer.
        ///
        /// ⚠⚠ WHY THIS EXISTS (2026-10-29, found while closing the release review). The guard
        /// on <c>WhereParam</c> stopped a typo from looking like an empty result — but the same
        /// typo on THIS file's methods still produced a confident wrong answer:
        ///   · <c>GroupByParam("Nonexistent Param")</c> → ONE group, key <c>""</c>, count = the
        ///     whole set. Measured live on TestModel: 9 walls came back as <c>1 group</c>.
        ///   · <c>SumParam("Nonexistent Param")</c>     → <c>0</c> — a total, not an error.
        ///   · <c>OrderByParam("Nonexistent Param")</c> → the list, unsorted, silently.
        /// A caller reads each of those as data. "1 group" says every wall shares a value;
        /// "0" says the total is zero. Both are false all-clears, which is the one answer this
        /// engine is not allowed to give.
        ///
        /// The check is SKIPPED, never guessed, when the set is not uniformly Elements — the
        /// reflection path for anonymous rows (<c>.Select(e =&gt; new { ... })</c>) has no Revit
        /// parameter set to judge a name against.
        /// </summary>
        private static void _requireAnswerableName<T>(IEnumerable<T> elements, string name, string caller)
            where T : class
        {
            if (elements == null || string.IsNullOrEmpty(name)) return;

            var list = elements as IList<T> ?? elements.ToList();
            if (list.Count == 0) return;

            var els = new List<Element>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is Element el) els.Add(el);
                else return;              // mixed or non-Revit rows — cannot judge
            }
            ElementExtensions._requireDeclaredParameter(els, name, caller);
        }

        // ── SORTING ───────────────────────────────────────────────────────

        /// <summary>
        /// Sorts ascending by a Revit parameter or C# property value.
        /// Automatically uses numeric sorting for Double/Integer parameters.
        /// </summary>
        public static PipelineEnumerable<T> OrderByParam<T>(this IEnumerable<T> elements, string name)
            where T : class
        {
            var list = elements.ToList();
            // Sorting is a transformation, not a filter — it neither adds nor removes
            // elements, so it stays silent in the pipeline while keeping the chain's
            // provenance for a following Take/Skip/Where.
            _requireAnswerableName(list, name, "OrderByParam");
            bool isNumeric = IsNumericParamGeneric(list, name);

            var sorted = isNumeric
                ? list.OrderBy(e => GetNumGeneric(e, name))
                : list.OrderBy(e => GetStrGeneric(e, name));
            return new PipelineEnumerable<T>(sorted)
            {
                FromPipeline = elements is PipelineEnumerable<T> pe && pe.FromPipeline,
                AlreadyTracked = true
            };
        }

        /// <summary>
        /// Sorts descending by a Revit parameter or C# property value.
        /// </summary>
        public static PipelineEnumerable<T> OrderByParamDesc<T>(this IEnumerable<T> elements, string name)
            where T : class
        {
            var list = elements.ToList();
            // Sorting is a transformation, not a filter — it stays silent in the pipeline
            // while keeping the chain's provenance for a following Take/Skip/Where.
            _requireAnswerableName(list, name, "OrderByParamDesc");
            bool isNumeric = IsNumericParamGeneric(list, name);

            var sorted = isNumeric
                ? list.OrderByDescending(e => GetNumGeneric(e, name))
                : list.OrderByDescending(e => GetStrGeneric(e, name));
            return new PipelineEnumerable<T>(sorted)
            {
                FromPipeline = elements is PipelineEnumerable<T> pe && pe.FromPipeline,
                AlreadyTracked = true
            };
        }

        private static bool IsNumericParamGeneric<T>(List<T> elements, string name) where T : class
        {
            var first = elements.FirstOrDefault();
            if (first == null) return false;

            if (first is Element e)
            {
                var p = e.LookupParameter(name);
                if (p == null && Enum.TryParse<BuiltInParameter>(name.Replace(" ", "_").ToUpper(), out var bip))
                    p = e.get_Parameter(bip);
                if (p != null)
                    return p.StorageType == StorageType.Double || p.StorageType == StorageType.Integer;

                var typeId = e.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId)
                {
                    var type = e.Document.GetElement(typeId);
                    if (type != null)
                    {
                        var tp = type.LookupParameter(name);
                        if (tp == null && Enum.TryParse<BuiltInParameter>(name.Replace(" ", "_").ToUpper(), out var typeBip))
                            tp = type.get_Parameter(typeBip);
                        if (tp != null)
                            return tp.StorageType == StorageType.Double || tp.StorageType == StorageType.Integer;
                    }
                }
            }

            var prop = first.GetType().GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            if (prop != null)
            {
                var t = prop.PropertyType;
                return t == typeof(double) || t == typeof(float) || t == typeof(int) || t == typeof(long) || t == typeof(decimal);
            }

            return false;
        }

        private static double GetNumGeneric<T>(T item, string name) where T : class
        {
            if (item is Element e) return e.GetNumInternal(name);

            var prop = item.GetType().GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            if (prop != null)
            {
                var val = prop.GetValue(item);
                if (val is double d) return d;
                if (val is float f) return (double)f;
                if (val is int i) return (double)i;
                if (val is long l) return (double)l;
                if (val is decimal dec) return (double)dec;
            }
            return 0;
        }

        private static string GetStrGeneric<T>(T item, string name) where T : class
        {
            if (item is Element e) return e.GetStr(name);

            var prop = item.GetType().GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.IgnoreCase);
            if (prop != null)
            {
                return prop.GetValue(item)?.ToString() ?? "";
            }
            return "";
        }

        // ── GROUPING ──────────────────────────────────────────────────────

        /// <summary>
        /// Groups by a parameter and renders a summary table (Group, Count).
        /// </summary>
        public static IEnumerable<object> GroupByParam<T>(this IEnumerable<T> elements, string groupBy)
            where T : class
        {
            var list = elements.ToList();
            _requireAnswerableName(list, groupBy, "GroupByParam");

            var results = list
                .GroupBy(e => GetStrGeneric(e, groupBy))
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    dynamic obj = new System.Dynamic.ExpandoObject();
                    obj.Group = g.Key;
                    obj.Count = g.Count();
                    return (object)obj;
                }).ToList();
            ExecutionGlobals.TrackPipeline(results.Count);
            return results;
        }

        /// <summary>
        /// Groups by a parameter and sums a numeric parameter per group.
        /// </summary>
        public static IEnumerable<object> GroupByParam<T>(this IEnumerable<T> elements, string groupBy, string sum, string unit = "")
            where T : class
        {
            var list = elements.ToList();
            _requireAnswerableName(list, groupBy, "GroupByParam");
            _requireAnswerableName(list, sum, "GroupByParam");

            var results = list
                .GroupBy(e => GetStrGeneric(e, groupBy))
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    dynamic obj = new System.Dynamic.ExpandoObject();
                    obj.Group = g.Key;
                    obj.Count = g.Count();
                    // ⚠ 2026-11-12: a grouped total is a QUANTITY, so it is exact like SumParam.
                    //   It used to be Math.Round(..., 3) with no way to opt out — the last
                    //   unconditional rounding in the engine.
                    // ⚠ UNIT (2026-12-15). Total used to be a plain double summed in "ft"
                    //   when no unit was passed — a length unit on an area total. Now it is a
                    //   UnitValue carrying the unit it was converted to, so the table header
                    //   says "Total (m²)" / "Total (ft²)": the passed unit, or the project's
                    //   display unit for the parameter's spec when none was passed.
                    var anyEl = g.Select(e => e as Element).FirstOrDefault();
                    string projectToken = ElementExtensions._projectUnitToken(anyEl, sum);
                    string rowUnit = !string.IsNullOrEmpty(unit)
                        ? unit
                        : (!string.IsNullOrEmpty(projectToken) ? projectToken : "ft");
                    double total = g.Sum(e =>
                    {
                        if (e is Element el) return el.GetNumInternal(sum).OutputUnit(rowUnit, -1);
                        return GetNumGeneric(e, sum);
                    });
                    obj.Total = new UnitValue(total, rowUnit);
                    return (object)obj;
                }).ToList();
            ExecutionGlobals.TrackPipeline(results.Count);
            return results;
        }
    }
}
