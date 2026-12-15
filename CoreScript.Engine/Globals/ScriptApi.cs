using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.DB.Mechanical;
using Autodesk.Revit.DB.Plumbing;
using Autodesk.Revit.DB.Electrical;
using Autodesk.Revit.UI;
using System;
using System.Collections.Generic;
using System.Linq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.PixelFormats;
using RestSharp;
using MiniExcelLibs;
using MathNet.Numerics;
using MathNet.Numerics.LinearAlgebra;
using MathNet.Numerics.Statistics;
using Microsoft.CSharp;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Provides the core API for Paracore scripts. 
    /// These members are available globally in every script via implicit static usings.
    /// </summary>
    public static partial class ScriptApi
    {
        private static ExecutionGlobals Globals => ExecutionGlobals.Current.Value ?? throw new InvalidOperationException("Script context is not available. Ensure the script is run through the engine.");

        /// <summary>
        /// Represents the active Revit UI application.
        /// <para>Provides access to UI events, ribbon panels, and the currently active document.</para>
        /// </summary>
        public static UIApplication UIApp => Globals.UIApp;

        /// <summary>
        /// Represents the currently active project document in the Revit user interface.
        /// <para>
        /// Use this to access UI-specific operations like the active selection
        /// (<see cref="Autodesk.Revit.UI.UIDocument.Selection">UIDocument.Selection</see>)
        /// or to prompt the user for input.
        /// </para>
        /// </summary>
        public static UIDocument UIDoc => Globals.UIDoc;

        /// <summary>
        /// Represents the currently active database level Document.
        /// </summary>
        public static Document Doc => Globals.Doc;

        /// <summary>
        /// Represents the currently active view in Revit.
        /// </summary>
        public static View ActiveView => Doc.ActiveView;

        /// <summary>
        /// Gets the current selection in the Revit user interface.
        /// </summary>
        public static List<Element> Selection => UIDoc.Selection.GetElementIds().Select(id => Doc.GetElement(id)).ToList();

        /// <summary>
        /// Prompts the user to pick a single element in the Revit UI.
        /// <para>
        /// ⚠⚠ THE PROMPT IS NOT DECORATION — IT IS THE ONLY SIGNAL THE USER GETS. Measured
        /// 2026-10-28 on the operator's own screen: a bare `Pick()` shows him **nothing** that
        /// says a selection is wanted. Revit's status bar carries the add-in's generic
        /// "Executing dynamic query … Running …", which appears for every call, so a pick is
        /// indistinguishable from a wall count until the cursor changes. He clicked only because
        /// he had asked for the pick.
        /// </para>
        /// <para>
        /// Revit's <c>PickObject(ObjectType, statusPrompt)</c> puts a caller-supplied sentence in
        /// the status bar for exactly as long as the pick is pending. So the no-argument form
        /// supplies a default one instead of passing <c>null</c>, and a caller that knows what it
        /// wants — "click the short wall by the stair" — should pass its own.
        /// </para>
        /// <para>Press Esc to cancel; Revit raises <c>OperationCanceledException</c>.</para>
        /// </summary>
        public static Element Pick(string prompt = "")
        {
            var text = string.IsNullOrWhiteSpace(prompt)
                ? "Paracore: select ONE element in Revit — press Esc to cancel"
                : prompt;

            return Doc.GetElement(
                UIDoc.Selection.PickObject(Autodesk.Revit.UI.Selection.ObjectType.Element, text));
        }

        /// <summary>
        /// A dictionary of parameters passed from the agent or UI context.
        /// </summary>
        public static Dictionary<string, object> Parameters => Globals.Parameters;

        /// <summary>
        /// Prints a message to the unified output console.
        /// <para>
        /// Supports standard string interpolation (e.g., <c>$"Count: {x}"</c>).
        /// </para>
        /// </summary>
        /// <param name="message">The message string to print. Use <c>$""</c> for variables.</param>
        public static void Println(string message)
        {
            Globals.Println(message);
        }

        public static void Println(object message)
        {
            Globals.Println(message);
        }

        /// <summary>
        /// Prints an empty line to the unified output console.
        /// </summary>
        public static void Println()
        {
            Globals.Println(""); // Restored for backward compatibility
        }

        /// <summary>
        /// Alias for <see cref="Println(string)">Println</see>. Prints a message to the console.
        /// </summary>
        public static void Print(string message)
        {
            Globals.Print(message);
        }

        public static void Print(object message)
        {
            Globals.Print(message);
        }


        /// <summary>
        /// Starts a new Revit transaction with the specified name and RETURNS what it did.
        /// </summary>
        /// <param name="name">The name of the transaction (appears in Undo menu).</param>
        /// <param name="action">The action to execute within the transaction scope. The current <see cref="Document"/> is passed as an argument.</param>
        /// <returns>
        /// A <see cref="TxReport"/> — the ids created, modified and deleted, plus an explicit
        /// <see cref="TxReport.RolledBack"/> flag.
        /// <para>
        /// ⚠ <b>Read it.</b> Revit answers a refused edit by rolling the transaction back and
        /// returning a status INSTEAD of throwing, so a write call that returns normally can
        /// still have changed nothing. A bare <c>Transact("…", () =&gt; …);</c> is fine — the
        /// report is PRINTED for you — but when you need to branch on the outcome, read this.
        /// </para>
        /// </returns>
        public static TxReport Transact(string name, Action<Document> action)
        {
            return Globals.Transact(name, action);
        }

        /// <summary>
        /// Starts a new Revit transaction with the specified name and RETURNS what it did.
        /// </summary>
        /// <param name="name">The name of the transaction (appears in Undo menu).</param>
        /// <param name="action">The parameterless action to execute within the transaction scope.</param>
        /// <returns>A <see cref="TxReport"/> — read <see cref="TxReport.RolledBack"/>.</returns>
        public static TxReport Transact(string name, Action action)
        {
            return Globals.Transact(name, action);
        }

        /// <summary>
        /// Regenerates the document — a safe wrapper around
        /// <see cref="Document.Regenerate">Document.Regenerate()</see>.
        /// <para>
        /// ⚠ <b>Why this exists.</b> <c>Doc.Regenerate()</c> requires an open transaction, and
        /// calling it without one throws Revit's generic
        /// <i>"Modification of the document is forbidden"</i> — a message that names neither the
        /// method nor the cause. This wrapper opens the transaction for you, so the safe path is
        /// also the easy one.
        /// </para>
        /// <para>
        /// ⚠ <b>You usually do not need it.</b> A committed transaction already regenerates, and
        /// <see cref="ExportImage">ExportImage</see> exports after the model has settled. Reach
        /// for <c>Regen()</c>
        /// only when you must force a regeneration <i>between</i> two reads in the same script,
        /// outside any transaction of your own.
        /// </para>
        /// </summary>
        public static void Regen()
        {
            // ⚠ The report is discarded HERE ON PURPOSE, not by accident: the regenerated model
            //   is already the answer, and Regen() is called from read paths that have no use
            //   for a created/modified id list. The report is still PRINTED by Tx itself, so a
            //   regeneration that Revit refused is never silent. (A bare statement would trip
            //   IDE0058, which is exactly the analyzer enforcing "discard this on purpose".)
            _ = Transact("Regenerate", () => Doc.Regenerate());
        }

        /// <summary>
        /// Renders data provided as a specific type in the UI.
        /// </summary>
        /// <param name="type">The type of display (e.g., "table", "chart-bar").</param>
        /// <param name="data">The structured data object to display.</param>
        public static void Show(string type, object data)
        {
            Globals.Output.Show(type, data);
        }

        /// <summary>
        /// Renders a list of objects as an interactive table in the Summary tab.
        /// </summary>
        public static void Table(object data)
        {
            Globals.Output.Table(data);
        }

        /// <summary>
        /// Renders elements as a compact table with columns adapted to element kind.
        /// Types/Symbols: Id | Family | Type | Category
        /// Instances with real Family/Type values: Id | Family | Type | Category
        /// Instances without Family/Type but with Area (Rooms, Areas): Id | Name | Area | Category
        /// Other instances without Family/Type: Id | Family | Type | Category with blank cells
        /// Use .Select() before .Table() for custom columns.
        /// Use .CombinedParams().Table() for full parameter discovery.
        /// </summary>
        public static void Table(IEnumerable<Element> elements)
        {
            // The element→compact-column adaptation is shared with the .Table() extension;
            // see Output.AdaptElementsForTable. It used to exist twice and could drift.
            var compact = Output.AdaptElementsForTable(elements);
            if (compact == null) return;

            Globals.Output.Table(compact);
        }

        /// <summary>
        /// Selects the specified elements in the Revit user interface and zooms to them.
        /// </summary>
        public static void Select(IEnumerable<Element> elements)
        {
            if (UIDoc == null)
            {
                return;
            }

            var ids = elements.Select(e => e.Id).ToList();
            UIDoc.Selection.SetElementIds(ids);
            Zoom(elements);
        }

        /// <summary>
        /// Temporarily isolates the specified elements in the active view and zooms to them.
        /// </summary>
        public static void Isolate(IEnumerable<Element> elements)
        {
            if (Doc == null || Doc.ActiveView == null)
            {
                return;
            }

            var ids = elements.Select(e => e.Id).ToList();
            var view = Doc.ActiveView;

            // ⚠⚠ ISOLATE MUTATES THE VIEW, so it needs a transaction — exactly as the
            //   collection extension `.Isolate()` (CollectionUIExtensions) already does. This
            //   global called IsolateElementsTemporary bare, so it threw "Attempt to modify the
            //   model outside of transaction" while `element.Isolate()` on the same element
            //   worked: one action, two different answers depending on how it was spelled.
            void Apply() => view.IsolateElementsTemporary(ids);
            if (Doc.IsModifiable) Apply();
            else _ = Tx.Transact(Doc, "Isolate Elements", Apply);

            Zoom(elements);
        }

        /// <summary>
        /// Zooms the active view to fit the specified elements.
        /// </summary>
        public static void Zoom(IEnumerable<Element> elements)
        {
            if (UIDoc == null)
            {
                return;
            }

            var elementList = elements.ToList();
            if (elementList.Count == 0)
            {
                return;
            }

            // Compute a union bounding box of all elements
            BoundingBoxXYZ unionBox = null;
            foreach (var el in elementList)
            {
                var bb = el.get_BoundingBox(Doc.ActiveView);
                if (bb == null)
                {
                    continue;
                }

                if (unionBox == null)
                {
                    unionBox = new BoundingBoxXYZ { Min = bb.Min, Max = bb.Max };
                }
                else
                {
                    unionBox.Min = new XYZ(
                        Math.Min(unionBox.Min.X, bb.Min.X),
                        Math.Min(unionBox.Min.Y, bb.Min.Y),
                        Math.Min(unionBox.Min.Z, bb.Min.Z));
                    unionBox.Max = new XYZ(
                        Math.Max(unionBox.Max.X, bb.Max.X),
                        Math.Max(unionBox.Max.Y, bb.Max.Y),
                        Math.Max(unionBox.Max.Z, bb.Max.Z));
                }
            }
            if (unionBox == null)
            {
                return;
            }

            var uiViews = UIDoc.GetOpenUIViews();
            var activeView = Doc.ActiveView;
            var currentUIView = uiViews.FirstOrDefault(v => v.ViewId == activeView.Id);

            if (currentUIView != null)
            {
                currentUIView.ZoomAndCenterRectangle(unionBox.Min, unionBox.Max);
            }
        }

        /// <summary>
        /// Renders a bar chart in the Summary tab. Data should have 'name' and 'value' properties.
        /// </summary>
        public static void BarGraph(object data)
        {
            Globals.Output.BarGraph(data);
        }

        /// <summary>
        /// Renders a pie chart in the Summary tab. Data should have 'name' and 'value' properties.
        /// </summary>
        public static void PieGraph(object data)
        {
            Globals.Output.PieGraph(data);
        }

        /// <summary>
        /// Renders a line chart in the Summary tab. Data should have 'name' and 'value' properties.
        /// </summary>
        public static void LineGraph(object data)
        {
            Globals.Output.LineGraph(data);
        }

        /// <summary>
        /// Sets the execution timeout for the current script. Default is 10 seconds.
        /// Call this at the start of your script if you need more time for long-running operations.
        /// </summary>
        public static void SetExecutionTimeout(int seconds)
        {
            ExecutionGlobals.SetExecutionTimeout(seconds);
        }

        /// <summary>
        /// Finds the first element of type T with the specified name or magic identity.
        /// </summary>
        public static T? GetElement<T>(string identity) where T : Element
        {
            // ⚠ An ID is answered BY ID, before the name scan — see TryResolveId.
            if (TryResolveId(identity) is Element byId)
            {
                return byId is T typed ? typed : null;
            }

            var collector = Core.ParameterOptionsComputer.CreateResilientCollector(Doc, typeof(T));
            return collector
                .Cast<Element>()
                .Where(e => e is T)
                .Cast<T>()
                .FirstOrDefault(x =>
                    x.Name.Equals(identity, StringComparison.OrdinalIgnoreCase) ||
                    Core.ParameterOptionsComputer.GetElementIdentity(x).Equals(identity, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Finds the first element matching the specified <b>id</b>, name or magic identity.
        /// </summary>
        public static Element? GetElement(string identity)
        {
            if (TryResolveId(identity) is Element byId)
            {
                return byId;
            }

            // Use a broad collector for generic discovery
            var collector = new FilteredElementCollector(Doc).WhereElementIsNotElementType();
            return collector
                .Cast<Element>()
                .FirstOrDefault(x =>
                    x.Name.Equals(identity, StringComparison.OrdinalIgnoreCase) ||
                    Core.ParameterOptionsComputer.GetElementIdentity(x).Equals(identity, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Resolves a bare element id, or null when the identity is not a number.
        /// <para>
        /// ⚠⚠ WHY THIS EXISTS. Both overloads above documented themselves as "name-or-id" while
        /// matching only <see cref="Element.Name">Element.Name</see> and the magic identity — there was no id
        /// branch at all, so <c>GetElement("359588")</c> returned <c>null</c> for EVERY id and the
        /// documented call silently produced nothing. The id is also the one identity a caller
        /// reliably holds: every table prints an Id column, so it is the natural thing to type.
        /// </para>
        /// <para>
        /// A non-numeric identity returns null and falls through to the name scan, so a wall
        /// genuinely named "123" still resolves by name.
        /// </para>
        /// </summary>
        private static Element? TryResolveId(string identity)
        {
            if (string.IsNullOrWhiteSpace(identity) || Doc == null) return null;

            if (!long.TryParse(identity.Trim(), out long idValue) || idValue <= 0) return null;

            return Doc.GetElement(new ElementId(idValue));
        }

        /// <summary>
        /// Finds all elements of type T in the document. ⚠ T alone decides INSTANCES vs TYPES:
        /// `GetElements&lt;Wall&gt;()` is wall instances, `GetElements&lt;WallType&gt;()` is the
        /// wall types. ⚠⚠ With NO category filter this scans the WHOLE document —
        /// `GetElements&lt;FamilyInstance&gt;()` returns EVERY loadable instance in the model and
        /// `GetElements&lt;FamilySymbol&gt;()` every symbol, so prefer
        /// `GetElements&lt;FamilyInstance&gt;("Doors")` unless you truly want all of them.
        /// </summary>
        public static PipelineEnumerable<T> GetElements<T>() where T : Element
        {
            var collector = Core.ParameterOptionsComputer.CreateResilientCollector(Doc, typeof(T));
            var results = collector
                .Cast<Element>()
                .Where(e => e is T)
                .Cast<T>()
                .ToList();
            return new PipelineEnumerable<T>(results, track: false);
        }

        /// <summary>
        /// Finds all elements of type T belonging to a specific category. Example:
        /// `GetElements&lt;FamilyInstance&gt;("Doors")`. ⚠ T decides INSTANCES vs TYPES and it is
        /// the ONLY thing that does: `GetElements&lt;FamilyInstance&gt;("Doors")` is door
        /// instances, while `GetElements&lt;FamilySymbol&gt;("Doors")` is the door symbols (the
        /// types). ⚠ A LOADABLE family needs BOTH — the C# class in the angle brackets and the
        /// CATEGORY name in the string (there is no `StructuralColumn` type: it is
        /// `GetElements&lt;FamilyInstance&gt;("Structural Columns")`); a SYSTEM family needs no
        /// category at all — `GetElements&lt;Wall&gt;()`. A category with 0 instances returns an
        /// EMPTY list — never a substitute set of types.
        /// </summary>
        public static PipelineEnumerable<T> GetElements<T>(string categoryName) where T : Element
        {
            var computer = new Core.ParameterOptionsComputer(Doc);
            var results = computer.ComputeElementOptions(typeof(T).Name, categoryName)
                .Cast<T>()
                .ToList();

            // ⚠⚠ A ZERO MUST BE VISIBLE. Before this, `GetElements<FamilyInstance>("Doors")` on a
            //    project with no doors returned an empty list and printed NOTHING — so "there are
            //    no doors" and "the call never ran" were indistinguishable, and the caller had to
            //    guess which. The string overload has always reported its zero; this one is the
            //    spelling a script uses when it wants real FamilyInstance objects, so it needs the
            //    same sentence. (Skipped when T is itself an ElementType: a type query that finds
            //    no types is answered by the count, not by an "instances" line.)
            if (results.Count == 0 && !typeof(ElementType).IsAssignableFrom(typeof(T)))
            {
                Println($"[INFO] GetElements<{typeof(T).Name}>(\"{categoryName}\"):"
                    + " 0 instances in this document.");
            }

            return new PipelineEnumerable<T>(results, track: false);
        }


        /// <summary>
        /// Finds all INSTANCES belonging to a specific BuiltInCategory. Example:
        /// `GetElements(BuiltInCategory.OST_Doors)`. ⚠ The result is typed `Element`, not the
        /// concrete class — cast it, or use the typed spelling `GetElements&lt;Wall&gt;()`. Works
        /// with Params hydrated BuiltInCategory properties.
        /// </summary>
        public static PipelineEnumerable<Element> GetElements(BuiltInCategory category)
        {
            var results = new FilteredElementCollector(Doc)
                .OfCategory(category)
                .WhereElementIsNotElementType()
                .ToList();
            return new PipelineEnumerable<Element>(results, track: false);
        }

        /// <summary>
        /// Discovery helper for the REPL: one string that resolves a CATEGORY or a CLASS name —
        /// `GetElements("Doors")`, `GetElements("Walls")`. ⚠⚠ The result is UNTYPED
        /// (`PipelineEnumerable&lt;Element&gt;`) whatever the name resolved to, so CAST to use a
        /// concrete type's members — `GetElements("Walls").Cast&lt;Wall&gt;()` — or use the typed
        /// `GetElements&lt;Wall&gt;()` instead. ⚠ A CATEGORY name yields its INSTANCES; a name
        /// that is ITSELF a type name (`"WallType"`, `"FamilySymbol"`) yields TYPES instead, and
        /// the INFO line says which. A valid category with 0 instances returns an EMPTY list and
        /// SAYS SO — naming WHAT it resolved to; it never substitutes the category's types.
        /// <para>
        /// ⚠⚠ TWO SPELLING RULES, and they are not the same rule:
        /// <list type="bullet">
        /// <item>A CATEGORY name is user-facing text. Plural and singular both resolve
        /// (`"Doors"` = `"Door"`) and the space is optional (`"Structural Columns"` =
        /// `"StructuralColumns"`). SUBCATEGORIES resolve too, at any depth — `"Property Lines"`
        /// is a subcategory of Site, not a top-level category.</item>
        /// <item>A CLASS name is an identifier. It is accepted here as well as in the angle
        /// brackets — `GetElements("PropertyLine")` == `GetElements&lt;PropertyLine&gt;()` — but
        /// always spelled EXACTLY as intellisense gives it. A class name never contains a space:
        /// `"Property Line"` is not a class, it is the category, and it resolves as one.</item>
        /// </list>
        /// An unknown name THROWS with near matches — `GetMagicNames()` lists everything
        /// targetable.
        /// </para>
        /// </summary>
        public static PipelineEnumerable<Element> GetElements(string categoryOrClass)
        {
            var computer = new Core.ParameterOptionsComputer(Doc);

            // ⚠ ONE LOOKUP, ONE VERDICT. The verdict is produced by the same call that collects
            //   the elements, so the sentence below cannot describe a resolution that never
            //   happened.
            var results = computer.ComputeElementOptions(categoryOrClass, null, out var resolution);

            if (results.Count > 0)
            {
                // ⚠ ALL-TYPES is now reachable ONLY when the NAME is itself a type name
                //   ("WallType", "FamilySymbol"), because the automatic instance→type fallback was
                //   REMOVED on 2026-10-14 (ParameterOptionsComputer.GetGenericElements). So this is
                //   not a "fallback" any more and must not be described as one: it is reported as
                //   what it is, and the sentence cannot be misread as "your instances are here".
                if (results.All(e => e is ElementType))
                {
                    Println($"[INFO] {categoryOrClass}: {results.Count} TYPE(s) — the name resolves to"
                        + " a type class. For instances of a category use GetElements(\"<Category>\");"
                        + " for a loadable family's symbols use GetElements<FamilySymbol>(\"<Category>\").");
                }
            }
            else if (!resolution.IsResolved)
            {
                // ⚠⚠ A GENUINE TYPO — and ONLY a typo reaches this throw. The verdict comes from
                //    the resolver that just failed to match, never from a second function's
                //    opinion about validity. That separation IS the fix: the old code asked
                //    `IsKnownElementName` whether the name was real, and that function stripped
                //    spaces from CLASS names — so `GetElements("Property Lines")`, a name the
                //    resolver could not resolve (the category is a SUBCATEGORY of Site), was
                //    certified valid and answered "valid Class or Category with 0 instances".
                throw new ArgumentException(resolution.UnknownMessage());
            }
            else
            {
                // ⚠⚠ A RESOLVED NAME WITH NOTHING IN IT. An empty list is a real answer, but it
                //    must NAME WHAT IT LOOKED AT. Without that, "there are 0" is indistinguishable
                //    from "the lookup never happened" — which is exactly how a false zero sent an
                //    agent off to build a duplicate property line on 2026-10-31.
                if (resolution.Kind == Core.NameResolutionKind.Enum)
                {
                    Println($"[INFO] \"{resolution.Requested}\" is the enum {resolution.Matched}, not an"
                        + " element class — an enum has no instances to collect. Use ComputeOptions"
                        + " to list its members.");
                }
                else
                {
                    Println($"[INFO] \"{resolution.Requested}\" resolved to {resolution.Describe()},"
                        + " which has 0 instances in this document.");
                }
            }

            return new PipelineEnumerable<Element>(results, track: false);
        }

        /// <summary>
        /// Lists all potential "Magic" strings targetable by
        /// <see cref="GetElements(string)">GetElements("Category")</see>.
        /// Includes Categories (top level AND subcategories), Class names, and Family names
        /// available in the document.
        /// </summary>
        public static List<string> GetMagicNames()
        {
            var docCategories = AllCategoryNames();
            var familyNames = new FilteredElementCollector(Doc).OfClass(typeof(Family)).Cast<Family>().Select(f => f.Name);

            // Standard Classes commonly used
            var commonClasses = new[] { "Wall", "Floor", "Roof", "Window", "Door", "Room", "Level", "View", "Sheet" };

            return docCategories
                .Concat(familyNames)
                .Concat(commonClasses)
                .Distinct()
                .OrderBy(s => s)
                .ToList();
        }

        /// <summary>
        /// Every category name in the document at ANY depth, top level and subcategories.
        /// <para>
        /// ⚠⚠ `Settings.Categories` holds the TOP LEVEL ONLY, and some of the most-wanted
        /// categories are nested: "Property Lines" is a subcategory of Site. A list built from
        /// the top level alone omits names that <see cref="GetElements(string)">GetElements("Category")</see>
        /// can resolve, and an agent reading it concludes the name does not exist.
        /// </para>
        /// </summary>
        private static List<string> AllCategoryNames()
        {
            var names = new List<string>();
            var stack = new Stack<Category>();
            foreach (Category c in Doc.Settings.Categories) stack.Push(c);

            while (stack.Count > 0)
            {
                var c = stack.Pop();
                names.Add(c.Name);
                foreach (Category s in c.SubCategories) stack.Push(s);
            }

            return names.Distinct().OrderBy(s => s).ToList();
        }

        /// <summary>
        /// Lists all Revit categories currently available in the document — top level AND
        /// subcategories, at any depth.
        /// </summary>
        public static List<string> GetCategories()
        {
            return AllCategoryNames();
        }
    }
}
