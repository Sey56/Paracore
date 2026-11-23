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

    public class Output
    {
        // ══ Structured-output ROUTING KEYS ═══════════════════════════════════
        // ⚠ These strings are a WIRE CONTRACT, not labels. They are serialized
        // into the structured-output payload and switched on by the UI, so
        // changing one raises NO compile error anywhere — it silently changes
        // what the UI renders (a chart becomes a bare word, or nothing).
        // Keep in sync with the TypeScript consumers:
        //   rap-web/src/components/layout/OutputPanel/OutputPanel.tsx:32
        //   rap-web/src/features/automation/components/ScriptInspector/
        //       StructuredOutputViewer.tsx:675,712,724,728

        /// <summary>Interactive data grid. Consumed as <c>type === 'table'</c>.</summary>
        public const string TypeTable = "table";

        /// <summary>Bar chart.</summary>
        public const string TypeBarChart = "chart-bar";

        /// <summary>Pie chart.</summary>
        public const string TypePieChart = "chart-pie";

        /// <summary>Line chart.</summary>
        public const string TypeLineChart = "chart-line";

        /// <summary>Prefix shared by every chart type (used for the pipeline marker).</summary>
        public const string ChartPrefix = "chart";

        private readonly ICoreScriptContext _context;

        public Output(ICoreScriptContext context)
        {
            _context = context;
        }

        public void Show(string type, object data)
        {
            Show(type, data, capExempt: false);
        }

        /// <summary>
        /// Emits a structured item and records whether the MCP may truncate it.
        /// <para>
        /// ⚠ <paramref name="capExempt"/> travels on the wire as <c>cap_exempt</c> — the MCP
        /// summariser caps every table at 50 rows, which is right for an element dump and wrong
        /// for a parameter schema. It is a FACT FROM THE PRODUCER, not a hint the consumer
        /// infers; see <see cref="SchemaRows"/>.
        /// </para>
        /// </summary>
        public void Show(string type, object data, bool capExempt)
        {
            // Only expand elements if we are rendering a table
            var toSerialize = MaterializeForSerialization(data, type == TypeTable);
            if (toSerialize == null)
            {
                return; // Suppress empty data structures entirely
            }
            var json = JsonSerializer.Serialize(toSerialize, ExecutionGlobals.SerializerOptions);
            _context.AddStructuredOutput(type, json, capExempt);

            // Pipeline diagnostic: mark visualization as rendered
            // -1 = chart-type, -2 = table
            int marker = type.StartsWith(ChartPrefix) ? -1 : -2;
            ExecutionGlobals.TrackPipeline(marker);
        }

        /// <summary>
        /// Materializes lazy IEnumerables and converts anonymous types (from Roslyn scripting)
        /// to dictionaries so System.Text.Json can serialize them reliably.
        /// If expandElements is true, it also detects homogeneous Revit element collections
        /// and automatically extracts ALL parameters as columns.
        /// </summary>
        private static object MaterializeForSerialization(object data, bool expandElements = false)
        {
            if (data == null || data is string || data is byte[])
            {
                return data;
            }

            if (data is System.Collections.IEnumerable enumerable)
            {
                // 1. Materialize to a list immediately to avoid double-iteration issues
                var items = new List<object>();
                foreach (var item in enumerable)
                {
                    if (item != null) items.Add(item);
                }

                if (items.Count == 0) return null;

                // 2. Try Smart Expansion for Revit Elements
                if (expandElements)
                {
                    // Filter out deleted/invalid elements to prevent serialization crashes
                    var elements = items.OfType<Element>().Where(e => e.IsValidObject).ToList();
                    
                    // Only expand if the WHOLE collection is Revit elements (ignoring invalid ones)
                    if (elements.Count > 0 && elements.Count == items.OfType<Element>().Count())
                    {
                        var first = elements[0];
                        var firstCatId = first.Category?.Id?.Value;
                        
                        // Check homogeneity on a small sample for performance
                        bool isHomogeneous = elements.Take(5).All(e => e.Category?.Id?.Value == firstCatId);

                        if (isHomogeneous)
                        {
                            // DYNAMIC DISCOVERY: Extract ALL parameter names from the first element and its Type.
                            // Since all elements share the same category, they share the same parameter set.
                            var paramNames = first.Parameters.Cast<Parameter>()
                                .Where(p => p.HasValue)
                                .Select(p => p.Definition.Name)
                                .ToList();

                            var typeId = first.GetTypeId();
                            if (typeId != null && typeId != ElementId.InvalidElementId)
                            {
                                var elementType = first.Document.GetElement(typeId);
                                if (elementType != null)
                                {
                                    paramNames.AddRange(elementType.Parameters.Cast<Parameter>()
                                        .Where(p => p.HasValue)
                                        .Select(p => p.Definition.Name));
                                }
                            }

                            var schema = paramNames
                                .Distinct()
                                .OrderBy(n => n)
                                .ToList();

                            // CAPTURE DATA: Id + Name + every parameter value
                            var resultList = new List<object>();
                            foreach (var el in elements)
                            {
                                var row = new Dictionary<string, object>
                                {
                                    ["Id"] = el.Id.Value,
                                    ["Name"] = el.Name,
                                };

                                foreach (var key in schema)
                                {
                                    try
                                    {
                                        row[key] = el.GetVal(key);
                                    }
                                    catch { row[key] = "-"; }
                                }
                                resultList.Add(row);
                            }
                            return resultList;
                        }
                    }
                }

                // 3. Fallback: Standard Materialization (handles anonymous types)
                var list = new List<object>();
                foreach (var item in items)
                {
                    // Skip deleted elements
                    if (item is Element el && !el.IsValidObject) continue;

                    var itemType = item.GetType();

                    // BIM-FIX: If we are rendering a table (expandElements=true) and the data is a 
                    // simple primitive (string, enum, int), wrap it in an object so the UI 
                    // shows a "Value" column instead of splitting the string into letters.
                    if (expandElements && (itemType.IsPrimitive || itemType == typeof(string) || itemType.IsEnum))
                    {
                        list.Add(new Dictionary<string, object> { ["Value"] = item.ToString() });
                        continue;
                    }

                    bool isAnonymous = itemType.Name.StartsWith("<>") &&
                                       itemType.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false);

                    if (isAnonymous)
                    {
                        var dict = new Dictionary<string, object>();
                        foreach (var prop in itemType.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                        {
                            dict[prop.Name] = prop.GetValue(item);
                        }
                        list.Add(dict);
                    }
                    else
                    {
                        list.Add(item);
                    }
                }

                return list.Count == 0 ? null : list;
            }

            return data;
        }

        public void BarGraph(object data)
        {
            Show(TypeBarChart, data);
        }

        public void PieGraph(object data)
        {
            Show(TypePieChart, data);
        }

        public void Table(object data)
        {
            Show(TypeTable, data);
        }

        /// <summary>
        /// Renders a table, marking whether the MCP may truncate it.
        /// <para>⚠ <paramref name="capExempt"/> = every row matters (a parameter schema). See
        /// <see cref="Show(string, object, bool)"/>.</para>
        /// </summary>
        public void Table(object data, bool capExempt)
        {
            Show(TypeTable, data, capExempt);
        }

        public void LineGraph(object data)
        {
            Show(TypeLineChart, data);
        }

        /// <summary>
        /// Reads the first column name this element actually declares. Some categories have no
        /// Family/Type parameter; asking GetStr for one RAISES by design, so a default table
        /// checks before asking and omits an undeclared column.
        /// </summary>
        private static string TableColumn(Element e, params string[] names)
        {
            foreach (var name in names)
            {
                if (e.HasParam(name))
                {
                    try { return e.GetStr(name); }
                    catch { return ""; }
                }
            }
            return "";
        }

        private static string TableArea(Element e)
        {
            if (!e.HasParam("Area")) return "";
            try
            {
                // The raw value is in Revit's internal square feet. Convert to the PROJECT's
                // area unit, not a hard-coded m2 — a metric project shows m2, an imperial one ft2.
                double raw = e.GetNum("Area");
                var projectUnit = e.Document.GetUnits()
                    .GetFormatOptions(SpecTypeId.Area).GetUnitTypeId();
                string token = UnitExtensions._unitToken(projectUnit);
                if (string.IsNullOrEmpty(token)) return e.GetVal("Area");
                return raw.FormatUnit(token, 2);
            }
            catch
            {
                try { return e.GetVal("Area"); }
                catch { return ""; }
            }
        }

        /// <summary>
        /// Adapts a Revit element collection to a compact, honest table. The usual shape is
        /// Id | Family | Type | Category. When the collection does not declare Family or Type
        /// it falls back to Id | Name | Category and adds Area when declared. The choice is
        /// driven by declared parameters, not by category names, and no missing parameter is
        /// ever asked of GetStr — that is what made a default table raise on element sets.
        /// Returns <c>null</c> for an empty collection.
        /// <para>THE single implementation for both table entry points — the static
        /// <c>ScriptApi.Table(IEnumerable&lt;Element&gt;)</c> overload and the <c>.Table()</c>
        /// extension used to carry a copy each, and the two could drift.</para>
        /// </summary>
        internal static object? AdaptElementsForTable(IEnumerable<Element> elements)
        {
            var list = elements.ToList();
            if (list.Count == 0)
            {
                return null;
            }

            // Types / Symbols: FamilySymbol, WallType, FloorType, etc.
            // Instances:       FamilyInstance, Wall, Floor, etc.
            var first = list[0];
            string? familyName = (first is ElementType
                    ? new[] { "Family Name", "Family" }
                    : new[] { "Family", "Family Name" })
                .FirstOrDefault(first.HasParam);
            string? typeName = (first is ElementType
                    ? new[] { "Type Name", "Type" }
                    : new[] { "Type", "Type Name" })
                .FirstOrDefault(first.HasParam);

            bool hasFamily = familyName != null;
            bool hasType = typeName != null;
            bool useFallback = !hasFamily || !hasType;
            bool hasArea = useFallback && first.HasParam("Area");

            return list.Select(e =>
            {
                var row = new Dictionary<string, object> { ["Id"] = e.Id.Value };
                if (useFallback) row["Name"] = TableColumn(e, "Name");
                if (hasFamily) row["Family"] = TableColumn(e, familyName!);
                if (hasType) row["Type"] = TableColumn(e, typeName!);
                if (hasArea) row["Area"] = TableArea(e);
                row["Category"] = e.Category?.Name ?? "";
                return (object)row;
            });
        }
    }
}
