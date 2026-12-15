using Autodesk.Revit.DB;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace CoreScript.Engine.Globals
{
    /// <summary>
    /// Parameter getters — GetStr, GetNum, GetInt, GetVal, and type-level variants.
    /// </summary>
    public static partial class ElementExtensions
    {
        /// <summary>
        /// Does this element (or its type) declare a parameter with this name?
        ///
        /// ⚠⚠ WHY THIS EXISTS (2026-10-29 review). The reviewer noted that
        /// <c>GetStr("Nonexistent Param")</c> warns and returns <c>""</c> while
        /// <c>WhereParam</c> / <c>GroupByParam</c> / <c>SumParam</c> RAISE — "inconsistent".
        /// It is deliberate, and the reason is structural rather than cosmetic:
        ///
        ///   * A COLLECTION guard can raise, because it asks "does ANY element in this set
        ///     declare the name?" — one wrong name makes the whole aggregate silently zero,
        ///     which is the false all-clear this engine must never give.
        ///   * A single-element READ cannot, because absence per element is NORMAL in a mixed
        ///     set. `WhereParam("Type Mark", …)` over Walls + Grids legitimately finds the
        ///     parameter on some elements and not others: `_requireDeclaredParameter` passes
        ///     on the first hit, and the per-element read must then tolerate the misses.
        ///     Making `GetStr` throw would break that filter — a worse bug than the one it
        ///     would fix.
        ///
        /// So the asymmetry stays, and this method is the missing half: a caller that WANTS to
        /// probe now has a first-class way to ask instead of inferring from a blank string.
        /// An undeclared name and an empty value are different answers; this tells them apart.
        /// </summary>
        public static bool HasParam(this Element e, string name)
        {
            if (e == null || string.IsNullOrEmpty(name)) return false;
            // `Id` / `ElementId` are answered from the element itself, not from a declared
            // parameter — GetStr/GetNum resolve them, so existence must agree.
            if (_isElementIdName(name)) return true;
            return _declaresParameter(e, name);
        }

        /// <summary>
        /// Gets the parameter value as a string.
        /// Smart: Resolves ElementId names, handles Strings, falls back to C# Properties (Reflection),
        /// and finally formatted ValueStrings.
        /// <para>
        /// ⚠ 2026-11-12: numeric parameters are read from AsDouble() and are EXACT unless
        /// <paramref name="decimals"/> is supplied. AsValueString() inherits the PROJECT's display
        /// accuracy (Area accuracy 1 printed a 0.477 m2 wall as "0 m2"); this overload no longer
        /// does. Text / ElementId / yes-no values are still Revit's own strings.
        /// </para>
        /// </summary>
        public static UnitText GetStr(this Element e, string name, int decimals = -1)
        {
            var text = _getStr(e, name, decimals, out var unit);
            return new UnitText(text, unit);
        }

        private static string _getStr(Element e, string name, int decimals, out string unitToken)
        {
            unitToken = null;
            // ⚠ Guarded: step 5 below re-enters this method on the element's TYPE. That hop is gated
            //   (the type must actually declare the parameter) and terminates today, but it is a
            //   self-call — exactly the shape that overflowed the stack in GetVal. The guard costs a
            //   stack-pointer comparison and makes the family safe by construction rather than by
            //   the gate staying correct.
            using var _guard = Runtime.ScriptGuard.Enter("GetStr");

            if (e == null || string.IsNullOrEmpty(name)) return "";

            // 0. "Level" → category-specific lookup BEFORE parameter search.
            // Different Revit categories use different parameter names for
            // their level. Resolve the real parameter name first, then
            // delegate to the standard lookup chain.
            if (name.Equals("Level", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var alt in new[] { "Reference Level", "Base Level", "Base Constraint" })
                {
                    var lvlP = e.LookupParameter(alt);
                    if (lvlP != null && lvlP.HasValue)
                        return FormatParamValue(e, lvlP);
                }
                // Also try Native LevelId
                var nativeLvl = e.Document.GetElement(e.LevelId)?.Name;
                if (!string.IsNullOrEmpty(nativeLvl)) return nativeLvl;
            }

            // 1. Try standard name lookup FIRST (takes priority over BIP to avoid
            //    clashes like "Structural" matching a generic BIP instead of the
            //    element's actual parameter).
            var p = e.ResolveParam(name);
            if (p != null && p.HasValue)
            {
                var exact = _numericParamDisplay(p, decimals, false, out var unit);
                if (exact != null) { unitToken = unit; return exact; }
                return FormatParamValue(e, p);
            }

            // 2. Fall back to BuiltInParameter enum match
            if (Enum.TryParse<BuiltInParameter>(name.Replace(" ", "_").ToUpper(), out var bip))
            {
                var bp = e.get_Parameter(bip);
                if (bp != null && bp.HasValue)
                {
                    var exact = _numericParamDisplay(bp, decimals, false, out var unit);
                    if (exact != null) { unitToken = unit; return exact; }
                    return FormatParamValue(e, bp);
                }
            }

            // 2b. "Id" is the element's own handle, not a parameter — and it is the handle every
            //   caller already has (get_context, a .Select(e => new { e.Id }) table, the user's
            //   message). ⚠ MEASURED LIVE 2026-10-28, operator-reported from the desktop REPL:
            //   without this, GetStr("Id") fell through to step 3 below, matched the C# `Element.Id`
            //   property, saw an ElementId and returned the element's NAME — "PC 150 Concrete
            //   Masonry Units" for wall 359588. WhereParam("Id", "359588") then matched nothing and
            //   reported 0 rows. A plausible wrong answer, not an error.
            //   Deliberately AFTER the parameter and BuiltInParameter lookups: a project that really
            //   declares a parameter called "Id" still wins, so nothing is shadowed.
            if (_isElementIdName(name)) return e.Id.Value.ToString();

            // 3. Smart Fallback: Try C# Property via Reflection
            try
            {
                var prop = e.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop != null)
                {
                    var val = prop.GetValue(e);
                    if (val == null) return "";
                    if (val is Element re) return re.Name;
                    if (val is ElementId id) return e.Document.GetElement(id)?.Name ?? "";

                    if (val is double d)
                    {
                        // A native double is in Revit internal units. Convert with the project's
                        // own length unit, then apply ONLY the precision the caller asked for.
                        try
                        {
                            string token = UnitExtensions._unitToken(
                                e.Document.GetUnits().GetFormatOptions(SpecTypeId.Length).GetUnitTypeId());
                            if (token != null)
                            {
                                if (token.Length > 0) unitToken = token;
                                return d.FormatValueOnly(token, decimals);
                            }
                        }
                        catch { }
                        double n = decimals < 0 ? d : Math.Round(d, decimals, MidpointRounding.AwayFromZero);
                        return n.ToString(CultureInfo.InvariantCulture);
                    }

                    return val.ToString() ?? "";
                }
            }
            catch { }

            // 4. Native property fallback — "Level", "Name", "Category", etc.
            // ⚠⚠ ASK FOR THIS ONE NAME, NEVER FOR THE WHOLE TABLE (2026-11-29). This block used
            //   to call NativeProperties() and compare its `Property` column with a name it
            //   already held — building all twelve rows to read one. Two of those rows are
            //   WorksharingUtils round trips and one formats a curve length through the project's
            //   units, so a MISS (the common case: a name that no element of the type declares)
            //   cost ≈0.5 s on HGS RESIDENCE. Multiplied by a few thousand walls that froze
            //   Revit's single-threaded UI for tens of minutes with no dialog to clear.
            try
            {
                if (TryNativePropertyValue(e, name, out var nativeVal)
                    && !string.IsNullOrEmpty(nativeVal) && nativeVal != "-")
                    return nativeVal;
            }
            catch { }

            // 4b. "Level" fallback chain — different categories use different
            // parameter names. NativeProperties LevelId is empty for Structural
            // Framing; try the real parameter names.
            if (name.Equals("Level", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var alt in new[] { "Reference Level", "Base Level", "Base Constraint" })
                {
                    var v = e.GetStr(alt);
                    if (!string.IsNullOrEmpty(v)) return v;
                }
            }

            // 5. Type parameter fallback
            //
            // ⚠⚠ THE FALLBACK MUST NOT SPEAK FOR THE ELEMENT (fixed 2026-10-27, review round 6).
            //   `return type.GetStr(name)` re-entered this method on the TYPE, where the
            //   "is it declared?" check ran against the TYPE's parameters — and a type very
            //   often does NOT declare an instance parameter. Measured live: four windows,
            //   each `LookupParameter("Comments") != null` with no value set, produced
            //   `⚠ GetStr("Comments"): still no such parameter after N elements — the name is
            //   wrong for this whole set`. The name was right; the CALLER was told about a
            //   type it never mentioned. So the fallback is now gated: only ask the type when
            //   the type actually declares the parameter, which also means the recursion
            //   cannot warn (its own check would pass).
            var typeId = e.GetTypeId();
            if (typeId != null && typeId != ElementId.InvalidElementId)
            {
                var type = e.Document.GetElement(typeId);
                if (type != null && _declaresParameter(type, name))
                {
                    var typeText = _getStr(type, name, decimals, out var typeUnit);
                    unitToken = typeUnit;
                    return typeText;
                }
            }

            // ⚠⚠ "NOT FOUND" IS A CLAIM, SO CHECK IT BEFORE MAKING IT (fixed 2026-10-27).
            //   Reaching this line means no scope produced a VALUE — which is not the same
            //   as the parameter not existing. An existing parameter that is simply EMPTY
            //   (no value set on this element) falls through every branch above and used to
            //   be reported as "parameter not found ... check spelling", which sent agents
            //   hunting for a typo that was not there. Measured live: ~5 such warnings on a
            //   single Peek(). Only warn when the parameter is genuinely undeclared.
            if (!_declaresParameter(e, name))
            {
                _warnUnknownParameter(e, name, "GetStr");
                _throwIfCategoryLacksParameter(e, name, "GetStr");
            }
            return "";
        }

        /// <summary>
        /// Does this element (or its type) declare a parameter with this name, whether or
        /// not it holds a value? Used to tell "empty" apart from "misspelled".
        /// </summary>
        private static bool _declaresParameter(Element e, string name)
        {
            if (e == null || string.IsNullOrEmpty(name)) return false;
            try
            {
                if (e.ResolveParam(name) != null) return true;

                // ⚠⚠ `LookupParameter` CAN MISS A PARAMETER THAT EXISTS. Measured 2026-10-28 on
                //   TestModel.rvt: `type.LookupParameter("Image")` returned **null** while the
                //   same name was in the element's own parameter set, and `e.GetStr("Image")`
                //   on the wall returned "" without a warning one minute and warned the next —
                //   in the SAME session, with no rebuild in between. That is the whole
                //   explanation for a warning that "only comes on the first execution": the
                //   guard's ONLY existence test was a single volatile API call, so the answer
                //   depended on Revit's parameter materialisation, not on the name.
                //   ⇒ Scan the parameter SET before claiming a name does not exist. The set is
                //   the authoritative list, and it is the same list the discovery methods
                //   iterate — so the two can no longer disagree.
                foreach (Parameter q in e.Parameters)
                    if (string.Equals(q.Definition.Name, name, StringComparison.OrdinalIgnoreCase))
                        return true;

                if (Enum.TryParse<BuiltInParameter>(name.Replace(" ", "_").ToUpper(), out var bip)
                    && e.get_Parameter(bip) != null) return true;

                // A native property (Name, Category, …) is declared even when its text is "-".
                try
                {
                    // Existence only — the row's VALUE is never read here, so it must not be
                    // computed (see the note in GetStr step 4).
                    if (TryNativePropertyValue(e, name, out _)) return true;
                }
                catch { }

                var typeId = e.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId)
                {
                    var type = e.Document.GetElement(typeId);
                    if (type != null)
                    {
                        if (type.ResolveParam(name) != null) return true;
                        foreach (Parameter q in type.Parameters)   // same volatile-lookup reason
                            if (string.Equals(q.Definition.Name, name, StringComparison.OrdinalIgnoreCase))
                                return true;
                    }
                }
            }
            catch { }
            return false;
        }

        // ══ CATEGORY-LEVEL PARAMETER VERDICT ═════════════════════════════════
        // ⚠⚠ WHY A CATEGORY CHECK, NOT AN ELEMENT ONE (2026-11-06, operator report).
        //   A read that finds nothing has two very different meanings:
        //     • this ELEMENT has no value for a parameter the category does declare
        //       (legitimate — an empty cell), and
        //     • the NAME does not exist for this category at all (a typo, or the wrong
        //       category) — and answering that with 0.0 is the worst outcome a QUANTITY
        //       can have, because 0 reads as a measurement.
        //   The element alone cannot tell them apart, and `_declaresParameter` is
        //   deliberately narrow. The CATEGORY can: MEASURED LIVE on Revit 2027
        //   (2026-11-06, paracore-gen probe, door 376493): `Base Offset` / `Top Offset`
        //   resolve through NO route (LookupParameter null, no `Paracore ` alias, no
        //   BuiltInParameter, absent from both instance and type sets) yet the pipeline
        //   silently produced 0 in both columns.
        //   ⚠ The check runs ONLY on the failure path — a parameter that yields a value is
        //   never re-validated, so live behaviour can only change where it used to return 0
        //   or "". Consequence, stated plainly: a NAME THAT DOES NOT EXIST NOW THROWS
        //   instead of quietly measuring nothing. That is the requested trade.
        //   ⚠ Cost: one bounded scan per (category, process), cached, and only ever paid
        //   when a read has already failed. Mirrors ContextHandler.GetCategoryParameters,
        //   which samples an element of the category and unions instance + type names.
        private static readonly Dictionary<long, HashSet<string>> _categoryParamNames =
            new Dictionary<long, HashSet<string>>();

        /// <summary>How many elements of a category are sampled for the name index.</summary>
        private const int CategorySampleLimit = 50;

        /// <summary>
        /// Every parameter name the element's CATEGORY declares, instance and type, unioned
        /// over a bounded sample and cached per category for the process. <c>null</c> when the
        /// answer cannot be established (no category, no document) — in which case callers must
        /// NOT claim the name is wrong.
        /// </summary>
        private static HashSet<string> _declaredNamesForCategory(Element e)
        {
            var category = e?.Category;
            if (category == null) return null;

            long catId;
            try { catId = category.Id.Value; }
            catch { return null; }

            lock (_categoryParamNames)
            {
                if (_categoryParamNames.TryGetValue(catId, out var cached)) return cached;
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool built = false;
            try
            {
                var doc = e.Document;
                if (doc != null)
                {
                    _addParameterNames(e, names);
                    var seenTypes = new HashSet<long>();
                    int seen = 0;
                    var collector = new FilteredElementCollector(doc)
                        .OfCategoryId(category.Id)
                        .WhereElementIsNotElementType();
                    foreach (var el in collector)
                    {
                        if (el == null) continue;
                        _addParameterNames(el, names);
                        var tid = el.GetTypeId();
                        if (tid != null && tid != ElementId.InvalidElementId && seenTypes.Add(tid.Value))
                        {
                            var typeEl = doc.GetElement(tid);
                            if (typeEl != null) _addParameterNames(typeEl, names);
                        }
                        if (++seen >= CategorySampleLimit) break;
                    }
                    built = true;
                }
            }
            catch { /* a failed index must not become a wrong verdict */ }

            if (!built) return null;
            lock (_categoryParamNames) _categoryParamNames[catId] = names;
            return names;
        }

        /// <summary>
        /// Exact, whole-category test: does ANY element of this category (instance or type)
        /// declare a parameter with this name? Used only to confirm a name the sampled index
        /// did not contain, immediately before reporting it as wrong.
        /// </summary>
        private static bool _categoryDeclaresByName(Element e, string name)
        {
            try
            {
                var doc = e.Document;
                if (doc == null || e.Category == null) return false;

                var collector = new FilteredElementCollector(doc)
                    .OfCategoryId(e.Category.Id)
                    .WhereElementIsNotElementType();

                foreach (var el in collector)
                {
                    if (el == null) continue;
                    if (_declaresNameInSet(el, name)) return true;

                    var tid = el.GetTypeId();
                    if (tid != null && tid != ElementId.InvalidElementId)
                    {
                        var typeEl = doc.GetElement(tid);
                        if (typeEl != null && _declaresNameInSet(typeEl, name)) return true;
                    }
                }
            }
            catch { /* a failed confirmation must not become a conviction */ }
            return false;
        }

        private static bool _declaresNameInSet(Element el, string name)
        {
            try
            {
                foreach (Parameter p in el.Parameters)
                {
                    if (string.Equals(p?.Definition?.Name, name, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static void _addParameterNames(Element el, HashSet<string> names)
        {
            try
            {
                foreach (Parameter p in el.Parameters)
                {
                    var n = p?.Definition?.Name;
                    if (!string.IsNullOrEmpty(n)) names.Add(n);
                }
            }
            catch { }
        }

        /// <summary>
        /// Throws when the element's category does not declare this parameter AT ALL — the
        /// "this name is wrong for this category" case — and does nothing otherwise.
        /// <para>
        /// Called only after every read route has already failed, so it can never reject a
        /// parameter that would have produced a value. No category, no document, or an empty
        /// index means "cannot tell": return silently rather than accuse a correct name.
        /// </para>
        /// </summary>
        private static void _throwIfCategoryLacksParameter(Element e, string name, string caller)
        {
            if (e == null || string.IsNullOrEmpty(name)) return;
            if (_isElementIdName(name)) return;

            var declared = _declaredNamesForCategory(e);
            if (declared == null || declared.Count == 0) return;
            if (declared.Contains(name)) return;      // declared here — this element is just empty

            // ⚠⚠ THE INDEX IS A BOUNDED SAMPLE, SO IT CANNOT CONVICT ON ITS OWN.
            //   It unions names over at most CategorySampleLimit elements; a shared parameter
            //   declared only on a later family of the same category would be missing from it,
            //   and accusing a CORRECT name is worse than the silent zero we are fixing.
            //   So before throwing, confirm across the WHOLE category once. Paid only on the
            //   failure path, and the answer is folded back into the cached set so a second
            //   call is free.
            if (_categoryDeclaresByName(e, name))
            {
                lock (_categoryParamNames)
                {
                    try { declared.Add(name); } catch { }
                }
                return;
            }

            // ⚠⚠⚠ A PACK IS A PRODUCT, NOT A TYPO (2026-11-09, operator report: "the
            //   paras-takeoff connector used to work without any problems whatsoever").
            //   The strict throw above is a contract for the code a PERSON or AGENT writes —
            //   "Base Offset" on a Door must not read as 0. It is the WRONG contract for a
            //   pack, because a pack ships its own fallbacks and therefore PROBES names whose
            //   absence is the normal answer:
            //       paras-takeoff: sym.GetNum("b", "m")            // rebar/precast width
            //       paras-takeoff: el.GetStr("Structural Material") // only structural cats
            //   Measured live on the villa model (2026-11-09): HasParam("b")=false on Structural
            //   Foundations, HasParam("Structural Material")=false on Doors AND Ceilings. With
            //   the throw reaching them, export_collect_all finished with `sections done: []`
            //   and Earthwork/Roofing/Joinery/MetalWork/Finishing all died on their first
            //   element. ⚠ None of that was a pack regression: the RELEASED engine (v4.8.3,
            //   the tag HEAD is 7 commits past) warned and returned ""/0 for exactly these
            //   reads — the pack was compiled against that, and its compound-structure /
            //   MaterialNames / Length×b×h fallbacks are the intended handling.
            //   So: the strict answer applies to the SCRIPT (and engine internals keep their
            //   own judgement); code loaded from a pack assembly keeps the released contract.
            //   Detection is explicit — the caller's assembly declares IParacorePack — never a
            //   guess at Roslyn's script-assembly name. Paid only on the failure path.
            if (_callerIsPackCode()) return;

            int bestDistance = int.MaxValue;
            string bestName = null;
            foreach (var candidate in declared)
            {
                int d = _editDistance(name, candidate);
                if (d < bestDistance) { bestDistance = d; bestName = candidate; }
            }
            // Same tolerance as the element-level suggestion: one edit per four characters.
            int limit = Math.Max(2, name.Length / 4);
            var hint = bestName != null && bestDistance <= limit
                ? $" Did you mean \"{bestName}\"?"
                : string.Empty;

            var categoryName = "this element";
            try { categoryName = "Category " + (e.Category?.Name ?? "(unnamed)"); } catch { }

            throw new InvalidOperationException(
                $"{caller}(\"{name}\"): there is no \"{name}\" parameter in {categoryName}.{hint}"
                + " Use .CombinedParams().Table() to list the real names.");
        }

        /// <summary>
        /// A parameter that HAS a value can still hold the wrong KIND of value. Revit's
        /// AsDouble() answers 0 for ElementId and String parameters, which is a plausible
        /// lie: a Level such as "Base Constraint" reads as a real numeric zero and no
        /// name guard fires. Refuse it at the point of reading, with the correct accessor.
        ///
        /// Numeric storage types stay allowed: Double, and Integer (including the Yes/No
        /// checkbox handled by GetNum). Packs keep the released contract — they probe
        /// parameter names numerically and rely on a harmless 0 for a miss.
        /// </summary>
        private static void _requireNumericStorage(Parameter p, string name, string caller)
        {
            if (p == null || !p.HasValue) return;
            if (p.StorageType == StorageType.Double || p.StorageType == StorageType.Integer) return;
            if (_callerIsPackCode()) return;

            string actual = p.StorageType switch
            {
                StorageType.ElementId => "an ElementId (a Level, Material, etc.)",
                StorageType.String => "text (String)",
                StorageType.None => "no value (None)",
                _ => $"a value of type {p.StorageType}",
            };
            throw new InvalidOperationException(
                $"{caller}(\"{name}\"): this parameter stores {actual}, not a number — use GetStr(\"{name}\").");
        }

        /// <summary>
        /// Is the first frame OUTSIDE this assembly in a PACK assembly?
        ///
        /// Packs are loaded into the same isolated context as the engine (see
        /// <see cref="Packs.PackCatalog"/> and <see cref="Packs.IParacorePack"/>), so their code
        /// is a normal caller here. Frames from THIS assembly are skipped, because an engine
        /// helper invoked by a pack (GetLevelName, MaterialNames, …) must not answer for it.
        ///
        /// ⚠ Cached per assembly: GetTypes() over a pack is not free, but it runs at most once
        /// per assembly per process, and only after a read has already failed.
        /// </summary>
        private static bool _callerIsPackCode()
        {
            try
            {
                var engineAssembly = typeof(ElementExtensions).Assembly;
                // Skip this method and its direct caller; engine frames are ignored below.
                var trace = new StackTrace(2, false);
                foreach (var frame in trace.GetFrames())
                {
                    var asm = frame?.GetMethod()?.DeclaringType?.Assembly;
                    if (asm == null || asm == engineAssembly) continue;
                    return _packAssemblyCache.GetOrAdd(asm, _declaresPack);
                }
            }
            catch { /* frames are best-effort — never let diagnostics change behaviour */ }
            return false;
        }

        /// <summary>Assembly → "does it declare a pack?", filled on first failure per assembly.</summary>
        private static readonly ConcurrentDictionary<Assembly, bool> _packAssemblyCache = new();

        /// <summary>Does this assembly implement <see cref="Packs.IParacorePack"/>?</summary>
        private static bool _declaresPack(Assembly asm)
        {
            static bool Any(IEnumerable<Type> types)
            {
                foreach (var t in types)
                {
                    if (t == null || t.IsAbstract || t.IsInterface) continue;
                    if (typeof(Packs.IParacorePack).IsAssignableFrom(t)) return true;
                }
                return false;
            }

            try { return Any(asm.GetTypes()); }
            catch (ReflectionTypeLoadException ex) { return Any(ex.Types); }
            catch { return false; }
        }

        /// <summary>
        /// Tracks unknown parameter names, and WHICH elements have already reported each one.
        ///
        /// ⚠⚠ THE IDS ARE THE POINT (fixed 2026-10-27). This used to be a plain counter, so the
        /// message said "still no such parameter after 75 elements" after 4 windows — the number
        /// was CALLS, not elements, and it accumulated across the whole session including calls
        /// about a different collection. A warning that overstates its own evidence is worse than
        /// no number at all: the reader cannot tell "this name is wrong everywhere" from "this
        /// name was asked about 75 times".
        /// </summary>
        private static readonly Dictionary<string, HashSet<long>> _warnedParams =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Warn that a parameter name does not exist on this element, naming the CLOSEST real
        /// parameter when there is one. Printed on the first sighting, then once per 25 elements.
        ///
        /// ⚠⚠ `GetNum` AND `GetInt` DID NOT WARN AT ALL BEFORE 2026-10-27 — only `GetStr` did.
        /// Measured by the pre-release review: `GetStr("Fire Ratng")` reported "parameter not
        /// found", while `GetNum("Unconnected Hieght", "m")` returned <b>0</b> in silence. A
        /// misspelled name then looks exactly like a real zero, which is the worst failure a
        /// QUANTITY can have: a BOQ line reading 0 m² looks like a measurement, not a typo.
        ///
        /// ⚠ The count is not decoration. In a `.Select` over hundreds of elements one line per
        /// element is noise and one line in total hides that the name is wrong for the WHOLE
        /// set — which is the case that matters.
        /// </summary>
        private static void _warnUnknownParameter(Element e, string name, string caller)
        {
            if (string.IsNullOrEmpty(name)) return;

            if (!_warnedParams.TryGetValue(name, out var elements))
            {
                elements = new HashSet<long>();
                _warnedParams[name] = elements;
            }
            elements.Add(e.Id.Value);
            int seen = elements.Count;

            if (seen != 1 && seen % 25 != 0) return;

            try
            {
                if (seen == 1)
                {
                    ScriptApi.Println(
                        $"⚠ {caller}(\"{name}\"): no parameter of that name on this element."
                        + _closestParameterName(e, name)
                        + " Check the spelling, or use .CombinedParams().Table() to see the real names.");
                }
                else
                {
                    ScriptApi.Println(
                        $"⚠ {caller}(\"{name}\"): no such parameter on any of {seen} elements — the "
                        + "name is wrong for this whole set, not just one element.");
                }
            }
            catch { /* silent — diagnostics are best-effort */ }
        }

        /// <summary>
        /// The real parameter name closest to <paramref name="name"/>, as a ready-made
        /// ` Did you mean "..."?` fragment — or "" when nothing is close enough.
        ///
        /// ⚠ A suggestion is the difference between a warning the caller acts on and one it
        /// reads past. "Unconnected Hieght" is two transpositions from the truth, and "check
        /// the spelling" does not find it faster than naming it does.
        /// </summary>
        private static string _closestParameterName(Element e, string name)
        {
            try
            {
                int bestDistance = int.MaxValue;
                string bestName = null;
                foreach (var candidate in _parameterNames(e))
                {
                    int d = _editDistance(name, candidate);
                    if (d < bestDistance) { bestDistance = d; bestName = candidate; }
                }

                // One edit per four characters, never fewer than two — so a 5-letter typo can
                // still match, while "Level" is not "helped" to "Elevation".
                int limit = Math.Max(2, name.Length / 4);
                if (bestName != null && bestDistance <= limit)
                    return $" Did you mean \"{bestName}\"?";
            }
            catch { }
            return "";
        }

        /// <summary>
        /// True for the names that mean "this element's own Id" rather than a parameter name.
        /// Both spellings are accepted: "Id" is what a person or a model writes, "ElementId" is
        /// the Revit type they see in the API. GetStr/GetNum answer both from the element itself.
        /// </summary>
        internal static bool _isElementIdName(string name) =>
            string.Equals(name, "Id", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "ElementId", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Can GetStr/GetNum answer this name for this element AT ALL — by any of the routes they
        /// use, not only by a declared parameter? Mirrors their lookup chain: a declared parameter,
        /// a BuiltInParameter enum name, a C# property, or a native property.
        ///
        /// ⚠⚠ THE GUARD MUST ASK THIS, NOT "IS IT A PARAMETER" (found before release, 2026-10-29).
        ///   `WhereParam("Level", "Level 1")` is DOCUMENTED (EXTENSION_METHODS.md) and works: GetStr
        ///   resolves "Level" through the Reference Level / Base Level / Base Constraint alias chain,
        ///   and no element DECLARES a parameter literally called "Level". A guard that asked only
        ///   about parameters would have turned a documented, working filter into a hard error —
        ///   the guard would have been the bug. Same for "Name" and "Category" (native properties)
        ///   and for BuiltInParameter names.
        /// </summary>
        private static bool _canResolveName(Element e, string name)
        {
            if (e == null || string.IsNullOrEmpty(name)) return false;
            if (_declaresParameter(e, name)) return true;

            // "Level" is a magic alias — see the note above.
            if (name.Equals("Level", StringComparison.OrdinalIgnoreCase)) return true;

            try
            {
                if (Enum.TryParse<BuiltInParameter>(name.Replace(" ", "_").ToUpper(), out _)) return true;
                if (e.GetType().GetProperty(name,
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase) != null)
                    return true;
            }
            catch { }

            try
            {
                // Existence only — never the whole table (see the note in GetStr step 4).
                if (TryNativePropertyValue(e, name, out _)) return true;
            }
            catch { }

            return false;
        }

        /// <summary>
        /// Refuse a filter whose parameter name NO element in the set declares.
        ///
        /// ⚠⚠ WHY THIS EXISTS (release review, 2026-10-28). `WhereParam("Nonexistent Param", "x")`
        /// returned **0 — silently**. The only diagnostic was <c>GetStr</c>'s per-element warning,
        /// and that is throttled by <c>_warnedParams</c>: it prints for the FIRST element carrying
        /// a given bad name in a session, then stays quiet until the 25th. Measured live on
        /// TestModel: the first call warned, and every later call returned a bare <c>0</c>. So the
        /// caller could not tell "no element matches" from "that parameter does not exist" — and
        /// the one warning it did get said "on this element" and named <c>GetStr</c>, while the
        /// caller had asked about a whole collection.
        ///
        /// A typo must never look like an empty result. That is a false all-clear, which is the
        /// one answer this engine is not allowed to give. The check short-circuits on the first
        /// element that DOES declare the name, so the normal path costs one extra lookup.
        /// </summary>
        internal static void _requireDeclaredParameter(IReadOnlyList<Element> elements,
                                                       string name, string caller)
        {
            // "Id" is a real filter even though no element DECLARES a parameter by that name —
            // GetStr/GetNum answer it from the element itself. Without this the guard would
            // reject the one filter an agent is most likely to reach for.
            if (_isElementIdName(name)) return;

            // Nothing to judge: an empty set cannot prove a name wrong, and the callers do their
            // own argument validation for a null/blank name.
            if (elements == null || elements.Count == 0 || string.IsNullOrEmpty(name)) return;

            for (int i = 0; i < elements.Count; i++)
                if (_canResolveName(elements[i], name))
                    return;                       // some route answers it — a real filter

            var cats = new List<string>();
            for (int i = 0; i < elements.Count && cats.Count < 6; i++)
            {
                var c = elements[i]?.Category?.Name;
                if (!string.IsNullOrEmpty(c) && !cats.Contains(c)) cats.Add(c);
            }

            var where = cats.Count > 0 ? " (" + string.Join(", ", cats) + ")" : "";
            var hint = _closestParameterName(elements[0], name);
            if (string.IsNullOrEmpty(hint))
                hint = " Use .CombinedParams().Table() to list the real names.";

            throw new InvalidOperationException(
                $"{caller}: no parameter named \"{name}\" on any of the {elements.Count} "
                + $"element(s){where}.{hint}");
        }

        /// <summary>
        /// Refuse a ZERO result whose VALUE does not exist anywhere in the document, when the
        /// parameter holds an element reference (Level, Base/Top Constraint, Material, View, Phase).
        ///
        /// ⚠⚠ WHY THIS EXISTS (operator report, 2026-11-23). `WhereParam("Level", "Level 1")` on a
        /// document with nine differently-named Levels returned a bare `0` — indistinguishable from
        /// "Level 1 exists but no wall is on it". Measured on the live document the same day:
        /// `WhereParam("Level", "Ground Level")` ALSO returned `0`, and "Ground Level" IS a real
        /// Level. The name guard above cannot help: "Level" resolves fine through the alias chain.
        /// A wrong VALUE must not look like an empty result, for the same reason a wrong NAME must
        /// not — the name guard's own comment states the rule. The message is deliberately ONE
        /// line: name the bad value, point at the project, and stop (operator ruling, 19:49).
        ///
        /// ⚠ THE CHECK IS AGAINST THE DOCUMENT CATALOG, NOT THE FILTERED SET. Testing whether any
        /// wall matched would call the "Ground Level" case a defect too. Only the document's Levels
        /// (or Materials/Views/Phases) can say whether the value is a possible value at all.
        ///
        /// ⚠ SCOPE IS DELIBERATELY NARROW: this runs only for the exact string equality overload,
        /// only after a zero result, and only when the name is the "Level" alias or an ElementId
        /// parameter whose category `_referenceCategoriesFor` recognises. Free text ("Comments",
        /// "Mark", even "Level Description") keeps its zero, and contains/starts/!= keep theirs —
        /// a partial value is not an element name. The "no reference" spellings are exempt, so
        /// filtering for unconstrained elements is still possible.
        /// </summary>
        internal static void _requireKnownReferenceValue(IReadOnlyList<Element> elements,
                                                          string name, string value, string caller)
        {
            if (elements == null || elements.Count == 0) return;
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(value)) return;

            var s = value.Trim();
            if (s.Length == 0 || s == "-1" || s.Equals("<None>", StringComparison.OrdinalIgnoreCase)
                || s.Equals("Unconnected", StringComparison.OrdinalIgnoreCase)
                || s.Equals("None", StringComparison.OrdinalIgnoreCase)) return;

            Document doc;
            try { doc = elements[0].Document; }
            catch { return; }
            if (doc == null) return;

            // ⚠ PROVE IT IS A REFERENCE, NOT JUST A NAME CONTAINING "Level". The write path
            // gates on StorageType == ElementId before it calls _referenceCategoriesFor — do the
            // same here, or a text parameter named "Level Description" would be misjudged.
            // The "Level" ALIAS is the one exception: no element declares a parameter literally
            // called "Level"; GetStr resolves it via Reference Level / Base Level / Base
            // Constraint / LevelId, and every such source is an ElementId reference.
            bool isReference;
            try
            {
                isReference = name.Equals("Level", StringComparison.OrdinalIgnoreCase);
                for (int i = 0; i < elements.Count && !isReference; i++)
                {
                    var p = elements[i].ResolveParam(name);
                    if (p != null && p.StorageType == StorageType.ElementId) isReference = true;
                }
            }
            catch { return; }
            if (!isReference) return;                            // free text: zero is a valid answer

            // The write path already owns the one authority for "which elements can this
            // parameter hold?" — reuse it rather than growing a second name→category map.
            HashSet<ElementId> allowed;
            try { allowed = _referenceCategoriesFor(doc, name); }
            catch { return; }
            if (allowed == null || allowed.Count == 0) return;   // no domain evidence, no judgment

            // Best effort only: if the catalog cannot be read, keep the old zero rather than
            // replacing a working filter with a new failure mode.
            List<string> candidates;
            try
            {
                candidates = new FilteredElementCollector(doc)
                    .WhereElementIsNotElementType()
                    .Where(e => e.Category != null && allowed.Contains(e.Category.Id))
                    .Select(e => e.Name)
                    .Where(n => !string.IsNullOrEmpty(n))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch { return; }

            // No domain evidence — cannot judge, so do not invent an error.
            if (candidates.Count == 0) return;
            if (candidates.Any(c => c.Equals(s, StringComparison.OrdinalIgnoreCase))) return;

            // ⚠ ONE LINE, by operator ruling 2026-11-23. The first version listed up to eight
            // names, a did-you-mean and two sentences of explanation; the operator called that
            // "too much noisy". The point is only that the value is unknown HERE — the real names
            // live in their project, so tell them to look there and stop.
            throw new InvalidOperationException(
                $"{caller}: no value \"{value}\" exists for parameter \"{name}\" in this project — "
                + "check the real values in your model.");
        }

        /// <summary>
        /// Every parameter name this element or its TYPE declares, deduplicated. The type is
        /// included because GetStr/GetNum fall back to it — so its names are the real
        /// candidates, not just the instance's.
        /// </summary>
        private static IEnumerable<string> _parameterNames(Element e)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var elements = new List<Element> { e };
            try
            {
                var typeId = e.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId)
                {
                    var t = e.Document.GetElement(typeId);
                    if (t != null) elements.Add(t);
                }
            }
            catch { }

            foreach (var el in elements)
            {
                foreach (Parameter p in el.Parameters)
                {
                    string n = null;
                    try { n = p?.Definition?.Name; } catch { }
                    if (!string.IsNullOrEmpty(n) && seen.Add(n)) yield return n;
                }
            }
        }

        /// <summary>Levenshtein distance — local and dependency-free.</summary>
        private static int _editDistance(string a, string b)
        {
            a = (a ?? "").ToLowerInvariant();
            b = (b ?? "").ToLowerInvariant();
            if (a.Length == 0) return b.Length;
            if (b.Length == 0) return a.Length;

            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (int j = 0; j <= b.Length; j++) prev[j] = j;

            for (int i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= b.Length; j++)
                {
                    int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
                }
                var swap = prev; prev = cur; cur = swap;
            }
            return prev[b.Length];
        }

        /// <summary> Gets the parameter value converted to a specific unit as a string (no suffix).
        /// Exact by default (decimals = -1); pass decimals to round. No unit → the project's
        /// display unit, same as GetStr(name).
        /// <para>⚠ Returns <see cref="UnitText"/> (implicitly a string) carrying the unit so a
        /// table column built from it can be labelled with it (2026-12-15).</para> </summary>
        public static UnitText GetStr(this Element e, string name, string unit, int decimals = -1)
        {
            if (e == null) return "";
            // No unit supplied → the project's display unit, same as GetStr(name) (2026-12-15).
            if (string.IsNullOrWhiteSpace(unit)) return e.GetStr(name, decimals);
            return new UnitText(e.GetNumInternal(name).FormatValueOnly(unit, decimals), unit);
        }

        /// <summary>
        /// Paracore parameter name map — the "Paracore " prefix was dropped
        /// from all shared parameters (bare names are the convention, matching
        /// IsWetRoom / IsExterior). Bare is authoritative; the prefixed name is
        /// the legacy alias still found in projects created before the rename.
        /// </summary>
        private static readonly Dictionary<string, string> _paramAliasBare = new(StringComparer.Ordinal)
        {
            ["Paracore IsDoorWin"] = "IsDoorWin",
            ["Paracore IsParapetWall"] = "IsParapetWall",
            ["Paracore IsFenceWall"] = "IsFenceWall",
            ["Paracore IsHandrailWall"] = "IsHandrailWall",
            ["Paracore IsExcavationMarker"] = "IsExcavationMarker",
            ["Paracore IsRoofSlab"] = "IsRoofSlab",
            ["Paracore IsGradeSlab"] = "IsGradeSlab",
            ["Paracore IsGradeBeam"] = "IsGradeBeam",
            ["Paracore_BOQ_Section"] = "BOQ_Section",
            ["Paracore_BOQ_Boundary"] = "BOQ_Boundary",
        };
        private static readonly Dictionary<string, string> _paramAliasPrefixed =
            _paramAliasBare.GroupBy(kv => kv.Value).ToDictionary(g => g.Key, g => g.First().Key);

        /// <summary>
        /// Parameter resolution with the Paracore migration alias. Legacy bare
        /// names (e.g. "IsDoorWin") transparently resolve to their migrated
        /// shared parameters ("Paracore IsDoorWin") — the engine's one-time
        /// rename removed the legacy binding, but user scripts keep using the
        /// names they always have. Returns null when neither name exists.
        /// </summary>
        internal static Parameter ResolveParam(this Element e, string name)
        {
            var p = e.LookupParameter(name);
            if (p != null) return p;
            if (string.IsNullOrEmpty(name)) return null;
            if (_paramAliasBare.TryGetValue(name, out var bare))            // legacy prefixed → bare
                return e.LookupParameter(bare);
            if (_paramAliasPrefixed.TryGetValue(name, out var prefixed))    // bare → legacy prefixed
                return e.LookupParameter(prefixed);
            if (!name.StartsWith("Paracore", StringComparison.OrdinalIgnoreCase))
                return e.LookupParameter("Paracore " + name);
            return null;
        }

        /// <summary>
        /// Raw parameter value in REVIT INTERNAL UNITS (feet / square feet). This is the
        /// engine-internal arithmetic path — filters, sums and unit-explicit overloads call
        /// this so they keep comparing and summing like-for-like. Public callers want
        /// <see cref="GetNum(Element,string)"/>, which reports in the project's display unit.
        /// </summary>
        internal static double GetNumInternal(this Element e, string name)
        {
            // ⚠ Guarded for symmetry with GetStr/GetVal — same family, same self-call shape.
            using var _guard = Runtime.ScriptGuard.Enter("GetNum");

            if (e == null) return 0.0;

            // 1. Try standard name lookup FIRST (see GetStr for rationale).
            var p = e.ResolveParam(name);
            if (p != null && p.HasValue)
            {
                _requireNumericStorage(p, name, "GetNum");

                // Yes/No checkbox — AsDouble() is unreliable; use AsInteger().
                if (p.StorageType == StorageType.Integer
                    && p.Definition is InternalDefinition pIntDef
                    && pIntDef.GetDataType() == SpecTypeId.Boolean.YesNo)
                    return p.AsInteger();
                return p.AsDouble();
            }

            // 2. Fall back to BuiltInParameter enum match
            if (Enum.TryParse<BuiltInParameter>(name.Replace(" ", "_").ToUpper(), out var bip))
            {
                var bp = e.get_Parameter(bip);
                if (bp != null && bp.HasValue)
                {
                    _requireNumericStorage(bp, name, "GetNum");

                    // Yes/No checkbox — AsDouble() is unreliable; use AsInteger().
                    if (bp.StorageType == StorageType.Integer
                        && bp.Definition is InternalDefinition bpIntDef
                        && bpIntDef.GetDataType() == SpecTypeId.Boolean.YesNo)
                        return bp.AsInteger();
                    return bp.AsDouble();
                }
            }

            // 2b. "Id" answered from the element itself — see the note in GetStr. This is the path
            //   `WhereParam("Id", 359588)` takes: an int literal binds to the (name, double)
            //   overload, which calls GetNum. Without this it reached the reflection fallback,
            //   found `Element.Id` was an ElementId rather than a double/int, and returned 0.0 —
            //   so a filter for one Id matched nothing and the pipeline read [9 → 0].
            if (_isElementIdName(name)) return e.Id.Value;

            try
            {
                var prop = e.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop != null)
                {
                    var val = prop.GetValue(e);
                    if (val is double d) return d;
                    if (val is float f) return (double)f;
                    if (val is int i) return (double)i;
                }
            }
            catch { }

            var typeId = e.GetTypeId();
            if (typeId != null && typeId != ElementId.InvalidElementId)
            {
                var type = e.Document.GetElement(typeId);
                // ⚠ Gated for the same reason as GetStr: the type must not answer for the
                //   element, and must not warn on its behalf. See the note in GetStr step 5.
                if (type != null && _declaresParameter(type, name)) return type.GetNumInternal(name);
            }

            // ⚠⚠ A SILENT ZERO IS THE WORST ANSWER THIS METHOD CAN GIVE (fixed 2026-10-27).
            //   Reaching here means no scope produced a VALUE — which is NOT the same as the
            //   parameter not existing. So warn only when it genuinely does not exist, exactly
            //   as GetStr does, and suggest the closest real name.
            if (!_declaresParameter(e, name))
            {
                _warnUnknownParameter(e, name, "GetNum");
                _throwIfCategoryLacksParameter(e, name, "GetNum");
            }
            return 0.0;
        }

        /// <summary>
        /// Gets a numeric parameter in the PROJECT'S display unit, EXACT unless decimals supplied.
        /// <para>
        /// ⚠⚠ UNIT RULE (2026-12-15). Omitting the unit used to mean "Revit internal units"
        /// (feet / square feet) — so <c>GetNum("Area")</c> returned 47.26 while
        /// <c>GetStr("Area")</c> returned 4.391 (m²) for the SAME room in a metric project. An
        /// agent asking for "the area" got an unlabelled number in a unit it never chose. Now an
        /// omitted unit means the project's own display unit, resolved from the parameter's unit
        /// type (the same source <see cref="_numericParamDisplay"/> uses), so GetNum and GetStr
        /// agree. An explicit unit still overrides; decimals=-1 stays exact. The raw internal
        /// value is preserved through <see cref="GetNumInternal"/> for filters/sums/aggregates.
        /// </para>
        /// </summary>
        public static UnitValue GetNum(this Element e, string name, int decimals = -1)
        {
            using var _guard = Runtime.ScriptGuard.Enter("GetNum");

            double raw = e.GetNumInternal(name);
            string token = _projectUnitToken(e, name);
            double value = string.IsNullOrEmpty(token)
                ? raw
                : raw.OutputUnit(token, -1);
            double rounded = decimals < 0 ? value : Math.Round(value, decimals, MidpointRounding.AwayFromZero);
            // Carries the project unit so a table header can say "Area (m²)" (2026-12-15).
            return new UnitValue(rounded, string.IsNullOrEmpty(token) ? null : token);
        }

        /// <summary>
        /// Resolve the unit token the PROJECT displays for a parameter — the same
        /// <c>p.GetUnitTypeId()</c> source GetStr/GetVal use, so all three accessors agree.
        /// Returns "" for a unitless/boolean value and for a parameter we cannot convert
        /// exactly (fractional feet+inches), in which case GetNum keeps the raw internal value.
        /// </summary>
        internal static string _projectUnitToken(Element e, string name)
        {
            if (e == null) return "";
            var p = e.ResolveParam(name);
            if (p == null && Enum.TryParse<BuiltInParameter>(name.Replace(" ", "_").ToUpper(), out var bip))
                p = e.get_Parameter(bip);
            if (p != null && p.StorageType == StorageType.Double)
                return UnitExtensions._unitToken(p.GetUnitTypeId()) ?? "";
            // A type may own the parameter when the instance does not.
            var typeId = e.GetTypeId();
            if (typeId != null && typeId != ElementId.InvalidElementId)
            {
                var type = e.Document.GetElement(typeId);
                if (type != null && type != e && _declaresParameter(type, name))
                    return _projectUnitToken(type, name);
            }
            return "";
        }

        /// <summary> Gets the parameter value as an integer. Falls back to C# Property. </summary>
        public static int GetInt(this Element e, string name)
        {
            if (e == null) return 0;

            // 1. Try standard name lookup FIRST (see GetStr for rationale).
            var p = e.ResolveParam(name);
            if (p != null && p.HasValue) return p.AsInteger();

            // 2. Fall back to BuiltInParameter enum match
            if (Enum.TryParse<BuiltInParameter>(name.Replace(" ", "_").ToUpper(), out var bip))
            {
                var bp = e.get_Parameter(bip);
                if (bp != null && bp.HasValue) return bp.AsInteger();
            }

            try
            {
                var prop = e.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
                if (prop != null)
                {
                    var val = prop.GetValue(e);
                    if (val is int i) return i;
                    if (val is bool b) return b ? 1 : 0;
                }
            }
            catch { }

            var typeId = e.GetTypeId();
            if (typeId != null && typeId != ElementId.InvalidElementId)
            {
                var type = e.Document.GetElement(typeId);
                // ⚠ Gated for the same reason as GetStr: the type must not answer for the
                //   element, and must not warn on its behalf. See the note in GetStr step 5.
                if (type != null && _declaresParameter(type, name)) return type.GetInt(name);
            }

            // Same rule as GetNum: 0 is a plausible value, so silence makes a typo invisible.
            if (!_declaresParameter(e, name))
            {
                _warnUnknownParameter(e, name, "GetInt");
                _throwIfCategoryLacksParameter(e, name, "GetInt");
            }
            return 0;
        }

        /// <summary>
        /// Gets a formatted value string.
        /// <para>
        /// ⚠⚠ NO LONGER WYSIWYG (2026-11-12). Numeric parameters are read from AsDouble(),
        /// converted to the parameter's OWN display unit and returned EXACT unless
        /// <paramref name="decimals"/> is supplied. It used to return AsValueString() verbatim,
        /// which inherits the PROJECT's display accuracy: with Area accuracy 1, a 0.477 m2
        /// wall printed as "0 m2" — faithful to the Properties palette, but the caller had no
        /// way to ask for more precision and a whole quantity disappeared. Text / ElementId /
        /// yes-no values are still Revit's own strings.
        /// </para>
        /// </summary>
        public static UnitText GetVal(this Element e, string name, int decimals = -1)
        {
            var text = _getVal(e, name, decimals, out var unit);
            return new UnitText(text, unit);
        }

        private static string _getVal(Element e, string name, int decimals, out string unitToken)
        {
            unitToken = null;
            // ⚠ Guarded because THIS method is one leg of the cycle that killed Revit on 2026-10-27:
            //   GetVal → GetTypeVal → GetElementType (returns self) → GetVal. The stack check fires
            //   before the guard page, so a recurrence is a catchable exception, not 0xc00000fd.
            using var _guard = Runtime.ScriptGuard.Enter("GetVal");

            if (e == null || string.IsNullOrEmpty(name)) return "-";

            var p = e.ResolveParam(name);
            if (p == null && Enum.TryParse<BuiltInParameter>(name.Replace(" ", "_").ToUpper(), out var bip))
            {
                p = e.get_Parameter(bip);
            }

            if (p != null)
            {
                var exact = _numericParamDisplay(p, decimals, true, out var unit);
                if (exact != null) { unitToken = unit; return exact; }
                var formatted = p.AsValueString();
                if (!string.IsNullOrEmpty(formatted)) return formatted;
                if (p.StorageType == StorageType.String) return p.AsString() ?? "-";
            }

            var fallback = _getStr(e, name, decimals, out var fallbackUnit);
            if (!string.IsNullOrEmpty(fallback)) { unitToken = fallbackUnit; return fallback; }

            // ⚠⚠ A TYPE IS ITS OWN TYPE — so this fallback MUST NOT fire on a type receiver.
            //   `GetElementType()` returns `e` for an ElementType (it has to: `GetTypeId()` is -1
            //   there), and `GetTypeVal(name)` delegates straight back into THIS method:
            //       GetVal → GetTypeVal → GetElementType() → GetVal → …
            //   an unbounded recursion. It took Revit down on 2026-10-27 (journal 4555: the
            //   TaskDialog was answered `1001 Allow`, the `CoreScript Code Executor` ExternalEvent
            //   started, and the journal then STOPPED — a stack overflow inside the script, not a
            //   Revit fault). It is reachable from three everyday shapes, not an exotic one:
            //       TypeParams() on a type  → InstanceParams() → GetVal() per parameter
            //       GetTypeStr("…") on a type → GetStr()
            //       GetVal("…") on a type     → this line
            //   Steps 1–3 above have ALREADY read this element's own parameters, so on a type
            //   there is no separate type left for a fallback to consult. Returning "-" here is
            //   the correct answer, not a short-circuit.
            if (e is ElementType) return "-";

            var typeVal = e.GetTypeVal(name, decimals);
            unitToken = typeVal.Unit;
            string typeValText = (string)typeVal;
            return string.IsNullOrEmpty(typeValText) || typeValText == "-" ? "-" : typeValText;
        }

        /// <summary>
        /// Gets the formatted value string in a specific unit (with suffix).
        /// Exact by default (decimals = -1); pass decimals to round. No unit → the project's
        /// display unit, same as GetVal(name).
        /// <para>⚠ Returns <see cref="UnitText"/> (implicitly a string) carrying the unit, so a
        /// table column built from it can be labelled "Area (m²)" — the unit stays in the header
        /// instead of repeating in every cell (2026-12-15).</para>
        /// </summary>
        public static UnitText GetVal(this Element e, string name, string unit, int decimals = -1)
        {
            if (e == null) return "-";
            // No unit supplied → the project's display unit, same as GetVal(name) (2026-12-15).
            if (string.IsNullOrWhiteSpace(unit)) return e.GetVal(name, decimals);
            return new UnitText(e.GetNumInternal(name).FormatUnit(unit, decimals), unit);
        }

        /// <summary>
        /// Gets the parameter value as a double converted FROM internal units to target units.
        /// <para>
        /// ⚠⚠ EXACT BY DEFAULT (2026-10-27). <c>decimals</c> defaults to <b>-1</b> = do not round;
        /// pass a number only when you want the rounded value. This used to default to 2, which
        /// made the reported QUANTITY a rounded approximation of the model: a 5.065 m wall came
        /// back as 5.07, a 915 mm door as 0.91 m, and a sum of 2-dp areas lost 0.012 m² on a
        /// nine-wall test model — the loss growing with the building. Since 2026-11-12 this is
        /// ONE rule: no value accessor rounds by default; pass `decimals` to any of them to
        /// round deliberately.
        /// </para>
        /// </summary>
        /// <summary>
        /// Gets a numeric parameter in a specific unit. Exact by default (decimals = -1); pass
        /// decimals to round. No unit → the project's display unit, same as GetNum(name).
        /// <para>
        /// ⚠ RETURNS <see cref="UnitValue"/> (implicitly a double) so a table built from this
        /// projection can label the column with the unit it was rendered in — "Area (m²)" for
        /// <c>GetNum("Area", "m2", 3)</c> (2026-12-15). Arithmetic, comparisons and LINQ all
        /// see a plain double.
        /// </para>
        /// </summary>
        public static UnitValue GetNum(this Element e, string name, string unit, int decimals = -1)
        {
            // No unit supplied → the project's display unit, same as GetNum(name) (2026-12-15).
            if (string.IsNullOrWhiteSpace(unit)) return e.GetNum(name, decimals);
            return new UnitValue(e.GetNumInternal(name).OutputUnit(unit, decimals), unit);
        }

        // ── Type parameter wrappers ──────────────────────────────────────

        public static Element GetElementType(this Element e)
        {
            // ⚠ THE CHOKEPOINT OF THE WHOLE FAMILY. Every type-parameter accessor resolves through
            //   here, and the `return e` below is what turns a resolution chain into a cycle. Guarding
            //   this single line of entry means no future reader added to this family can reintroduce
            //   the 2026-10-27 crash.
            using var _guard = Runtime.ScriptGuard.Enter("GetElementType");

            if (e == null) return null;

            // ⚠⚠ A TYPE IS ITS OWN TYPE. `Element.GetTypeId()` returns -1 for an ElementType,
            //   so the naive path returned null for exactly the receivers a caller reaches by
            //   asking for types — `GetElements<WallType>().First()`, a `FamilySymbol` handed
            //   back by NewType. Every reader built on this then returned ""/0, and every
            //   writer built on it (SetTypeVal / SetTypeNum, which are
            //   `e.GetElementType()?.SetVal(...)`) became a SILENT NO-OP: no throw, no warning,
            //   model unchanged, caller told it succeeded.
            //   `TypeInstanceCount` already carries this same `e is ElementType ? e.Id :
            //   e.GetTypeId()` distinction; this is the missing half of it.
            if (e is ElementType) return e;

            var id = e.GetTypeId();
            if (id == null || id == ElementId.InvalidElementId) return null;
            return e.Document.GetElement(id);
        }

        public static string GetTypeStr(this Element e, string name, int decimals = -1) => e.GetElementType()?.GetStr(name, decimals) ?? "";
        public static UnitText GetTypeStr(this Element e, string name, string unit, int decimals = -1) => e.GetElementType()?.GetStr(name, unit, decimals) ?? "";
        public static double GetTypeNum(this Element e, string name) => e.GetElementType()?.GetNum(name) ?? 0.0;
        /// <summary>Type-parameter twin of GetNum(name, unit) — exact by default, decimals = -1 means no rounding.</summary>
        public static UnitValue GetTypeNum(this Element e, string name, string unit, int decimals = -1) => e.GetElementType()?.GetNum(name, unit, decimals) ?? 0.0;
        public static int GetTypeInt(this Element e, string name) => e.GetElementType()?.GetInt(name) ?? 0;
        public static UnitText GetTypeVal(this Element e, string name, int decimals = -1) => e.GetElementType()?.GetVal(name, decimals) ?? new UnitText("-", null);
        public static UnitText GetTypeVal(this Element e, string name, string unit, int decimals = -1) => e.GetElementType()?.GetVal(name, unit, decimals) ?? new UnitText("-", null);

        // ── Helpers ──────────────────────────────────────────────────────

        /// <summary>
        /// The EXACT display value of a numeric parameter, built from AsDouble() instead of
        /// AsValueString(). AsValueString() inherits the project's display accuracy, so its
        /// precision was never the caller's choice. Returns null when the value is not a plain
        /// unit-bearing double (text, ElementId, integer, unitless, or a fractional unit we
        /// cannot convert) — the caller then falls back to Revit's own value string.
        /// </summary>
        internal static string _numericParamDisplay(Parameter p, int decimals, bool withSuffix)
            => _numericParamDisplay(p, decimals, withSuffix, out _);

        /// <summary>
        /// Same as <see cref="_numericParamDisplay(Parameter,int,bool)"/> and also reports the
        /// unit token the text was rendered in (null when none applied) so a table column can
        /// carry the unit in its header (2026-12-15).
        /// </summary>
        internal static string _numericParamDisplay(Parameter p, int decimals, bool withSuffix, out string unitToken)
        {
            unitToken = null;
            if (p == null || p.StorageType != StorageType.Double || !p.HasValue) return null;
            try
            {
                string token = UnitExtensions._unitToken(p.GetUnitTypeId());
                if (token == null) return null;
                double raw = p.AsDouble();
                if (token.Length == 0)
                {
                    double n = decimals < 0 ? raw : Math.Round(raw, decimals, MidpointRounding.AwayFromZero);
                    return n.ToString(CultureInfo.InvariantCulture);
                }
                unitToken = token;
                return withSuffix
                    ? raw.FormatUnit(token, decimals)
                    : raw.FormatValueOnly(token, decimals);
            }
            catch { return null; }   // no unit / unsupported unit — keep Revit's string
        }

        private static string FormatParamValue(Element e, Parameter p)
        {
            switch (p.StorageType)
            {
                case StorageType.String:
                    return p.AsString() ?? "";
                case StorageType.ElementId:
                    var id = p.AsElementId();
                    if (id == null || id == ElementId.InvalidElementId)
                    {
                        var vs = p.AsValueString();
                        return !string.IsNullOrEmpty(vs) ? vs : "";
                    }
                    // Prefer AsValueString for user-visible display values
                    // (e.g. "Family: Type" vs bare element Name).
                    var displayVal = p.AsValueString();
                    if (!string.IsNullOrEmpty(displayVal))
                        return displayVal;
                    var refEl = e.Document.GetElement(id);
                    if (refEl == null)
                    {
                        var cat = Category.GetCategory(e.Document, id);
                        if (cat != null) return cat.Name;
                        return "";
                    }
                    return refEl.Name;
                case StorageType.Double:
                case StorageType.Integer:
                    // Yes/No checkbox — AsValueString is unreliable for 0.
                    // Return the raw integer so 0/1 works bidirectionally
                    // and displays correctly in tables.
                    if (p.Definition is InternalDefinition intDef
                        && intDef.GetDataType() == SpecTypeId.Boolean.YesNo)
                        return p.AsInteger().ToString();

                    var valStr = p.AsValueString();
                    if (!string.IsNullOrEmpty(valStr)) return valStr;

                    return p.AsInteger().ToString();
                default:
                    return "";
            }
        }
    }
}
