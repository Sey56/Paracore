using Autodesk.Revit.UI;
using Autodesk.Revit.DB;
using CoreScript.Engine.Context;
using CoreScript.Engine.Core;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Collections.Generic;
using System.Linq;
using CoreScript.Engine.Models;
using CoreScript.Engine.Logging;
using System;
using System.Globalization;
using System.Runtime.Loader;
using System.Reflection;

namespace CoreScript.Engine.Globals
{

    public static class VisualizationExtensions
    {
        public static Element Peek(this Element e)
        {
            if (e == null) return e;

            // ⚠⚠ SAME DUPLICATE RULE AS InstanceParams — see ElementExtensions._isDuplicateParameterRow.
            //   Peek reads `e.Parameters` directly because it carries NumericValue and UIValue,
            //   which the schema rows do not, so it must apply the SHARED rule itself or it drifts.
            //   Measured 2026-10-29: a door listed `Category` twice and `Level` twice HERE while
            //   CombinedParams was already clean — the reviewer reported it as a CombinedParams
            //   bug, then corrected it to a Peek bug. Fixing only InstanceParams moved the symptom
            //   instead of removing it.
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var rows = new List<(string Parameter, string Storage, string StringValue, string NumericValue, string UIValue)>();
            foreach (Parameter p in e.Parameters)
            {
                if (ElementExtensions._isDuplicateParameterRow(seen, p, ElementExtensions._valueOf(p, e)))
                    continue;
                rows.Add((
                    p.Definition.Name,
                    p.StorageType.ToString(),
                    e.GetStr(p.Definition.Name),
                    p.StorageType == StorageType.Double ? e.GetNum(p.Definition.Name).ToString("F4")
                        : p.StorageType == StorageType.Integer ? e.GetInt(p.Definition.Name).ToString() : "-",
                    p.AsValueString() ?? "-"));
            }

            var snoopData = rows
                .OrderBy(r => r.Parameter)
                .Select(r => (object)new
                {
                    r.Parameter,
                    r.Storage,
                    r.StringValue,
                    r.NumericValue,
                    r.UIValue
                });

            // ⚠ capExempt: this is a PARAMETER DUMP, not a data table. Cutting it after 50 rows
            //   would hide parameters from the agent, which then reports them as missing. Same
            //   reasoning as SchemaRows — see that type.
            ExecutionGlobals.Current.Value?.Table(snoopData, capExempt: true);
            return e;
        }

        public static IEnumerable<Element> Peek(this IEnumerable<Element> data)
        {
            if (data == null) return data;
            foreach (var e in data) if (e != null) e.Peek();
            return data;
        }

        public static IEnumerable<T> Show<T>(this IEnumerable<T> data)
        {
            ExecutionGlobals.Current.Value?.Table(data);
            return data;
        }

        public static IEnumerable<T> Table<T>(this IEnumerable<T> data)
        {
            // ⚠⚠ A PARAMETER SCHEMA IS NOT A DATA TABLE (2026-10-27). The MCP summariser keeps
            // the first 50 rows of a big table plus the last two — right for an element dump the
            // agent can narrow, wrong for "what parameters exist?", where the list IS the answer
            // and a cut list makes a real parameter look missing. SchemaRows is how the engine
            // says which it emitted; the flag travels to the MCP so it never has to guess from
            // column names. Checked FIRST, before the element branch below.
            if (data is SchemaRows schema)
            {
                ExecutionGlobals.Current.Value?.Table(schema, capExempt: true);
                return data;
            }

            // Raw elements → compact view with columns adapted to element kind.
            // Already-processed data (GroupByParam, Select, etc.) → render as-is.
            // ⚠⚠ THE ELEMENT BRANCH MUST NOT BE SKIPPED (2026-12-15, live failure). This used
            //   to test `data is IEnumerable<Element>`, which a PipelineEnumerable<Room> is NOT:
            //   a user-defined implicit conversion (T → Element) does not apply to interface
            //   targets, so the test was false, and `GetElements("Rooms").Table()` fell through
            //   to the generic path — where Output.MaterializeForSerialization saw a homogeneous
            //   element collection and dumped every parameter. The adapted columns
            //   (Id | Name | Area (m²) | Category) were built by AdaptElementsForTable and never
            //   reached. Any sequence whose items are an Element subtype is an element collection,
            //   whatever its static type is. The branch is chosen from the type argument, not by
            //   enumerating (no side effects, no per-item cost): a Row or a string projection
            //   stays on the generic path. A PipelineEnumerable<Room> is checked by its element
            //   type (Room), because its only generic argument is the element type itself.
            IEnumerable<Element>? elementSequence = null;
            var dataType = data?.GetType();
            if (dataType != null && data is not Element && data is not string
                && dataType.IsGenericType && dataType.GetGenericTypeDefinition() != typeof(SchemaRows))
            {
                var args = dataType.GetGenericArguments();
                if (args.Length == 1 && typeof(Element).IsAssignableFrom(args[0]))
                    elementSequence = data.Cast<Element>();
            }
            if (elementSequence != null)
            {
                // Shared with the static ScriptApi.Table(IEnumerable<Element>) overload —
                // null means the collection was empty, so render nothing.
                var compact = Output.AdaptElementsForTable(elementSequence);
                if (compact == null) return data;

                ExecutionGlobals.Current.Value?.Table(compact);
            }
            else if (IsSingleRow(data))
            {
                // ⚠ A SINGLE ROW IS STILL A ROW (2026-12-15). `e.Table()` / `.First().Table()`
                //   used to fail to compile (CS1929): the only overloads take a sequence. An
                //   anonymous projection is NOT a sequence — it has no GetEnumerator — and used
                //   to fall through to MaterializeForSerialization, which returned the object
                //   itself and serialized it as one JSON object, not a one-row table. Wrapping
                //   it in a one-element list gives a real table with the same header rules.
                ExecutionGlobals.Current.Value?.Table(new[] { data });
            }
            else
            {
                ExecutionGlobals.Current.Value?.Table(data);
            }
            return data;
        }

        /// <summary>
        /// True for a value that is a single TABLE ROW rather than a sequence: an anonymous-type
        /// projection (from <c>.Select(… =&gt; new { … })</c>), or a scalar (a bare number / text,
        /// which the table renders in a "Value" column). Strings and dictionaries are sequences
        /// or keyed rows in their own right and are excluded.
        /// </summary>
        private static bool IsSingleRow<T>(T data)
        {
            if (data == null) return false;
            if (data is string || data is System.Collections.IDictionary || data is System.Collections.IEnumerable) return false;
            var t = data.GetType();
            return t.IsPrimitive || t.IsEnum || t == typeof(decimal)
                || (t.Name.StartsWith("<>") && t.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false));
        }

        public static IEnumerable<T> BarGraph<T>(this IEnumerable<T> data)
        {
            ExecutionGlobals.Current.Value?.BarGraph(data);
            return data;
        }

        public static IEnumerable<T> PieGraph<T>(this IEnumerable<T> data)
        {
            ExecutionGlobals.Current.Value?.PieGraph(data);
            return data;
        }

        public static IEnumerable<T> LineGraph<T>(this IEnumerable<T> data)
        {
            ExecutionGlobals.Current.Value?.LineGraph(data);
            return data;
        }
    }
}
