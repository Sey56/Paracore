using System;
using System.Collections;
using System.Collections.Generic;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Works out which unit each column of a table was rendered in, so the column HEADER can
    /// say so (<c>Area (m²)</c>) instead of leaving the reader to guess.
    /// <para>
    /// ⚠⚠ WHY A HEADER, NOT A CELL SUFFIX (2026-12-15). A unit in every cell (<c>3.406 m²</c>)
    /// makes the column non-numeric: it cannot be summed, compared or written back. The unit
    /// belongs in the header — one label per column, cells stay bare numbers.
    /// </para>
    /// <para>
    /// Where the unit comes from, in order:
    ///   1. <see cref="UnitValue"/>/<see cref="UnitText"/> cells — the unit the accessor that
    ///      produced them was asked for (<c>GetNum("Area", "m2", 3)</c> → <c>m²</c>), or the
    ///      project's display unit when the accessor was called without one.
    ///   2. <c>GroupByParam(groupBy, sum, unit)</c> totals — recorded explicitly by the method,
    ///      because the sum is computed through a raw internal read and never passes through a
    ///      unit-carrying accessor.
    /// Nothing else. A column the engine cannot attribute keeps its bare name.
    /// </para>
    /// </summary>
    internal static class TableColumnUnits
    {
        /// <summary>Header → display unit ("Area" → "m²") for the given rows.</summary>
        internal static Dictionary<string, string> ForRows(IEnumerable? rows)
        {
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            if (rows == null) return found;

            foreach (var row in rows)
            {
                if (row == null) continue;

                if (row is IDictionary<string, object?> dict)
                {
                    foreach (var kv in dict) Take(found, kv.Key, UnitOf(kv.Value));
                    continue;
                }

                if (row is IDictionary untyped)
                {
                    foreach (DictionaryEntry kv in untyped)
                        Take(found, kv.Key?.ToString() ?? "", UnitOf(kv.Value));
                    continue;
                }

                var type = row.GetType();
                foreach (var prop in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                {
                    if (!prop.CanRead || prop.GetIndexParameters().Length > 0) continue;
                    try { Take(found, prop.Name, UnitOf(prop.GetValue(row))); }
                    catch { /* a property that throws simply contributes no unit */ }
                }
            }
            return found;
        }

        /// <summary>Display label for a column: "Area (m²)" when the column has a unit, else the name.</summary>
        internal static string Label(string header, IReadOnlyDictionary<string, string> units)
        {
            if (string.IsNullOrEmpty(header) || units == null || units.Count == 0) return header;
            if (!units.TryGetValue(header, out var unit) || string.IsNullOrEmpty(unit)) return header;
            if (header.IndexOf('(') >= 0) return header;      // already labelled by the producer
            return header + " (" + UnitExtensions._displayUnit(unit) + ")";
        }

        /// <summary>
        /// The unit a column's values were rendered in, from the first value that carries one:
        /// a <see cref="UnitValue"/> / <see cref="UnitText"/>, or a null-typed boxed
        /// <see cref="Nullable{T}"/> of one. Returns null when the value carries no unit.
        /// </summary>
        internal static string? UnitOf(object? value)
        {
            switch (value)
            {
                case UnitValue uv:
                    return string.IsNullOrEmpty(uv.Unit) ? null : uv.Unit;
                case UnitText ut:
                    return string.IsNullOrEmpty(ut.Unit) ? null : ut.Unit;
            }
            return null;
        }

        private static void Take(Dictionary<string, string> found, string header, string? unit)
        {
            if (string.IsNullOrEmpty(header) || string.IsNullOrEmpty(unit)) return;
            if (!found.ContainsKey(header)) found[header] = unit!;
        }
    }
}
