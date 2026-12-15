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

    public class ExecutionGlobals
    {
        public static readonly AsyncLocal<ExecutionGlobals> Current = new AsyncLocal<ExecutionGlobals>();

        public static readonly JsonSerializerOptions SerializerOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            ReferenceHandler = ReferenceHandler.IgnoreCycles,
            Converters = {
                new ElementIdConverter(),
                new RevitElementConverterFactory(),
                new DocumentConverter(),
                new XYZConverter(),
                new ParameterConverter(),
                new UnitValueConverter(),
                new UnitTextConverter(),
                new JsonStringEnumConverter()
            }
        };

        /// <summary>
        /// The filtering history of a submission — NOT a log of operations.
        /// <para>
        /// ⚠⚠ SEMANTICS (2026-12-15, user-directed redesign). The pipeline answers ONE question:
        /// "how many elements passed from this filter to the next?" Actions and transformations
        /// therefore do NOT contribute a number:
        ///   • POSITIVE N / 0 — the count at a FILTER stage (GetElements source, WhereParam,
        ///     Where, grouping). Counts are non-increasing: a filter removes elements or keeps
        ///     them all, it can never manufacture more.
        ///   • -1 = chart, -2 = table — a structured OUTPUT was rendered.
        ///   • -3 = ✓, -4 = ✗ — ONE mark for the write PHASE (emitted by <see cref="Tx"/> per
        ///     committed/rolled-back transaction, never one per element).
        ///   • -5 = ⊘ — a filter was handed ZERO elements by the previous stage. It cannot
        ///     filter nothing, so it is reported as "no input" rather than another misleading 0.
        /// </para>
        /// <para>
        /// E.g. [0] = GetElements returned nothing. [34, 17, -3] = 34 columns found, filtered
        /// to 17, one delete transaction succeeded. [34, 0, -5] = the first filter emptied the
        /// set and the next filter had no input.
        /// </para>
        /// </summary>
        public List<int> PipelineDiagnostics { get; } = new List<int>();

        /// <summary>A filter was given zero elements by the previous stage (rendered ⊘).</summary>
        internal const int PipeNoInput = -5;

        /// <summary>
        /// Per-run consolidation of write confirmations (see <see cref="ActionLedger"/>).
        /// <para>
        /// ⚠⚠ A TRANSACTION IS ONE ACTION (2026-12-15, user-directed). A mutating extension
        /// used to Println a line for EVERY element, so `col.Delete()` inside a loop printed 17
        /// near-identical lines while all 17 deletes shared ONE transaction. That contradicts the
        /// transaction itself and floods the transcript. Mutators now RECORD here; the host calls
        /// <see cref="FlushActions"/> once, after the transaction, to print a single summary line.
        /// </para>
        /// </summary>
        internal ActionLedger Actions { get; } = new ActionLedger();

        /// <summary>
        /// Print the one consolidated write-summary line, if any, and reset the ledger. Called
        /// by the host at the end of every submission on BOTH REPL funnels. Never throws.
        /// </summary>
        public void FlushActions()
        {
            if (!Actions.Any) return;
            try { Println(Actions.Render()); }
            catch { /* the summary is a diagnostic; it must never break a completed run */ }
            finally { Actions.Clear(); }
        }

        /// <summary>
        /// Record one mutator result into the current run's ledger. No-op without a script
        /// context (e.g. a gallery tool tick) — a diagnostic must never break the write.
        /// </summary>
        internal static void RecordAction(string verb, int done = 0, int skipped = 0,
                                          string? failure = null, string? reason = null)
        {
            Current.Value?.Actions.Record(verb, done, skipped, failure, reason);
        }

        /// <summary>Drop the ledger without printing — used by dry runs, whose writes are reverted
        /// and must not be reported as having happened.</summary>
        public void DiscardActions() => Actions.Clear();

        /// <summary>
        /// The script's events in the order they happened: <c>("text", message)</c> for each
        /// Println/Print, <c>("structured", index)</c> for each table/chart shown (index into
        /// <see cref="PipelineDiagnostics"/>'s structured items — see <see cref="StructuredOrder"/>).
        /// <para>
        /// ⚠⚠ WHY (2026-12-15). The REPL used to return Println text and structured tables as
        /// two separate fields with no relative order, and the MCP summariser always printed
        /// text first. A script that printed "before", then a table, then "after" came back as
        /// "before, after, table" — the reading order was wrong whenever a table sat between two
        /// prints. This log is the one ordered record of the run; the REPL response carries it
        /// as <c>output_sequence</c> and the summariser renders in this order.
        /// </para>
        /// </summary>
        public List<object> OutputSequence { get; } = new List<object>();

        /// <summary>Records one output event, in the order it happened.</summary>
        internal static void RecordOutput(string kind, object payload)
        {
            try { Current.Value?.OutputSequence.Add(new object[] { kind, payload }); }
            catch { /* the sequence is best-effort ordering; it must never break a run */ }
        }

        /// <summary>
        /// Serializes the ordered output events to a JSON string for the wire
        /// (<c>output_sequence</c>), or "" when the script produced no events.
        /// Format: a JSON array of <c>["text", "message"]</c> and <c>["structured", n]</c>
        /// where n is the 0-based index of the structured item among the structured outputs.
        /// </summary>
        public string OutputSequenceJson()
        {
            if (OutputSequence.Count == 0) return "";
            try { return System.Text.Json.JsonSerializer.Serialize(OutputSequence, SerializerOptions); }
            catch { return ""; }
        }

        /// <summary>
        /// Appends a diagnostic value to the pipeline diagnostics list.
        /// Thread-safe via AsyncLocal. Call from any extension method.
        /// <para>
        /// ⚠ A FILTER that receives zero elements from the previous stage must not report yet
        /// another <c>0</c> — it never had anything to filter, so the extra zero looks like a
        /// second filter that independently matched nothing. When a <c>0</c> count follows a
        /// <c>0</c> count, record <see cref="PipeNoInput"/> (⊘) instead. The FIRST zero is kept:
        /// that one is a real, informative empty result from a filter that had input.
        /// Markers (-1 chart, -2 table, -3 ✓, -4 ✗, -5 ⊘) are skipped while looking back so an
        /// output marker rendered between two filters cannot hide the empty-input case.
        /// </para>
        /// </summary>
        public static void TrackPipeline(int diagnostic)
        {
            var list = Current.Value?.PipelineDiagnostics;
            if (list == null) return;
            if (diagnostic == 0)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    int prev = list[i];
                    if (prev == 0) { list.Add(PipeNoInput); return; }
                    if (prev > 0) break; // the previous stage had elements — this 0 is a real result
                    // negative marker between filters — keep scanning for the last count
                }
            }
            list.Add(diagnostic);
        }

        /// <summary>
        /// Toggle for showing/hiding pipeline diagnostics in output.
        /// Bound to the Pipeline checkbox in the History tab.
        /// </summary>
        public static bool ShowPipeline { get; set; } = true;

        /// <summary>
        /// Injected by PipelineTrackingRewriter around USER-SCRIPT
        /// <c>GetElements(...)</c> calls. Logs the source count and returns the
        /// SAME PipelineEnumerable instance — the static type is preserved, so
        /// the shadowed <c>.Where</c> (with its own tracking) and the
        /// <c>.Count</c> property keep working.
        /// Engine internals call ScriptApi.GetElements directly (not rewritten)
        /// and never pass through here — engine-internal enumerations stay
        /// silent in the pipeline. Idempotent via AlreadyTracked.
        /// </summary>
        public static PipelineEnumerable<T> TrackSource<T>(PipelineEnumerable<T> pe)
        {
            if (pe == null) return pe;
            pe.FromPipeline = true;
            if (!pe.AlreadyTracked)
            {
                // A SOURCE reports its own count even when it is 0 — ⊘ is only for a FILTER
                // that inherits an empty input, never for a fresh GetElements call.
                Current.Value?.PipelineDiagnostics.Add(pe.Count);
                pe.AlreadyTracked = true;
            }
            return pe;
        }

        /// <summary>
        /// Injected by PipelineTrackingRewriter after intermediate LINQ methods (Select,
        /// OrderBy, Skip, GroupBy, …). Materializes the enumerable so evaluation happens at a
        /// fixed point and returns the snapshot for further chaining.
        /// <para>
        /// ⚠ SILENT IN THE PIPELINE (2026-12-15, user-directed redesign). Transformations are
        /// silent here: <c>Select</c>/<c>OrderBy</c> return the same number of rows they
        /// received, so a count would echo the previous stage. Narrowing operators
        /// (<c>Take</c>, <c>Skip</c>, <c>Distinct</c>, …) report their own count from
        /// <see cref="PipelineEnumerable{T}"/>, where the chain's provenance is known.
        /// </para>
        /// Returns a <see cref="PipelineEnumerable{T}"/> so the static type stays pipeline-aware
        /// and the next chained operator resolves to the tracking instance method.
        /// </summary>
        public static PipelineEnumerable<T> TrackEnumerable<T>(IEnumerable<T> source)
        {
            if (source is PipelineEnumerable<T> pe)
                return pe;

            return new PipelineEnumerable<T>(source.ToList()) { AlreadyTracked = true };
        }

        /// <summary>
        /// Ordered pipeline stage (OrderBy on a GetElements chain) — keep the pipeline-aware
        /// type so ThenBy/Take after it still track.  Silent: ordering is not a filter.
        /// </summary>
        public static PipelineOrderedEnumerable<T> TrackEnumerable<T>(PipelineOrderedEnumerable<T> source)
        {
            return source;
        }

        /// <summary>
        /// Records a DSL filter's result count and returns it as a pipeline stage that keeps
        /// the chain's provenance (so a following Take/Skip/Where still reports).
        /// </summary>
        public static PipelineEnumerable<T> TrackFilter<T>(IEnumerable<T> source, List<T> result)
        {
            TrackPipeline(result.Count);
            return new PipelineEnumerable<T>(result)
            {
                FromPipeline = source is PipelineEnumerable<T> pe && pe.FromPipeline,
                AlreadyTracked = true
            };
        }

        /// <summary>
        /// Ordered-chain overload — overload resolution picks this one when the
        /// wrapped call is OrderBy/OrderByDescending, keeping the static type
        /// IOrderedEnumerable&lt;T&gt; so a following .ThenBy() still compiles
        /// (the IEnumerable overload erased it and broke ThenBy with CS1061).
        /// Materializes once, stays silent in the pipeline, returns an ordered snapshot.
        /// </summary>
        public static IOrderedEnumerable<T> TrackEnumerable<T>(IOrderedEnumerable<T> source)
        {
            return new OrderedSnapshot<T>(source.ToList());
        }

        /// <summary>Materialized, ordered sequence — the sorted order is fixed at
        /// snapshot time; CreateOrderedEnumerable re-orders the snapshot for
        /// subsequent ThenBy chains.</summary>
        private sealed class OrderedSnapshot<T> : IOrderedEnumerable<T>
        {
            private readonly List<T> _items;
            public OrderedSnapshot(List<T> items) => _items = items;

            public IOrderedEnumerable<T> CreateOrderedEnumerable<TKey>(
                Func<T, TKey> keySelector, IComparer<TKey> comparer, bool descending)
                => descending ? _items.OrderByDescending(keySelector, comparer)
                              : _items.OrderBy(keySelector, comparer);

            public IEnumerator<T> GetEnumerator() => _items.GetEnumerator();
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        /// <summary>
        /// Injected by PipelineTrackingRewriter after terminal LINQ methods (First, Last,
        /// Single, etc.). Passes the item through unchanged.
        /// <para>
        /// ⚠ SILENT IN THE PIPELINE (2026-12-15). Taking one item is not a filter — it does not
        /// narrow a collection that is being passed on, it ends it. Emitting 1/0 here was the
        /// source of trailing "→ 1" noise and could also INCREASE the last reported count
        /// (17 → 1 → 17), which the pipeline must never do.
        /// </para>
        /// </summary>
        public static T TrackSingle<T>(T item)
        {
            return item;
        }

        // Timeout mechanism — per-execution instance fields, accessed via Current.Value
        private DateTime _executionDeadline = DateTime.MaxValue;
        private int _timeoutSeconds = 10; // Default 10 seconds

        /// <summary>
        /// When true, <c>ScriptApi.Files</c> refuses any path outside <see cref="FileAccessRoot"/>.
        ///
        /// <para>⚠⚠ <b>Defaults to FALSE, and that polarity is deliberate but uncomfortable.</b>
        /// Off is the historical behaviour: a gallery tool run from the desktop app keeps the
        /// full file access it has always had (<c>RoomFinishUpdater</c> reads and writes a CSV),
        /// and <c>execute_script</c> is that channel. Flipping the default would break shipped
        /// tools on the next build. The cost is that a NEW channel which forgets to set this
        /// gets the permissive behaviour, so the one place that must set it —
        /// <c>ReplSessionManager</c>, next to the <c>ScriptSandbox.ReplChannel</c> call — carries
        /// the flag and the comment. If a third code channel appears, it sets this too.</para>
        /// </summary>
        public bool ConfineFileAccess { get; set; }

        /// <summary>
        /// The folder <c>ScriptApi.Files</c> confines to. Null means
        /// <c>ScriptApi.Files.DefaultRoot</c> (<c>%LOCALAPPDATA%\Paracore\AgentWorkspace</c>,
        /// or <c>PARACORE_AGENT_WORKSPACE</c> when set).
        /// </summary>
        public string? FileAccessRoot { get; set; }

        public static void SetContext(ExecutionGlobals context)
        {
            Current.Value = context;
            // Initialize deadline when execution starts
            context._executionDeadline = DateTime.Now.AddSeconds(context._timeoutSeconds);
            // ⚠ The memory budget is GROWTH over this baseline, so it must be taken here — once
            //   per submission, before the snippet — and never re-taken mid-run (that would let a
            //   loop reset its own budget by calling anything that re-enters SetContext).
            context._memoryBaseline = GC.GetTotalMemory(false);
            context._budgetChecks = 0;

            // ⚠⚠ THE PER-RUN LEDGER RESETS HERE, at the same boundary and for the same reason as
            //   the budget above (2026-12-05). `Tx` records every transaction it COMMITTED so a
            //   later failure can say what is already in the model. It is per SUBMISSION, not per
            //   process: an entry left over from an earlier run would be reported as if this run
            //   had made it. This is the one line both funnels pass through — `CodeRunner` for a
            //   gallery tool, `ReplSessionManager` for a snippet — so the reset cannot be
            //   forgotten on one of them.
            Tx.BeginRun();
        }

        public static void ClearContext()
        {
            Current.Value = null;
        }

        public static void SetExecutionTimeout(int seconds)
        {
            var ctx = Current.Value;
            if (ctx == null) return;
            ctx._timeoutSeconds = seconds;
            ctx._executionDeadline = DateTime.Now.AddSeconds(seconds);
        }

        /// <summary>
        /// Sets this execution's wall-clock budget and arms the deadline from NOW.
        /// <para>
        /// Distinct from <see cref="SetExecutionTimeout"/>, which is the SCRIPT-FACING escape hatch
        /// and needs a live context. This is the HOST's call: it runs before the snippet, so the
        /// budget is correct from the first loop iteration, and it re-arms the deadline so a
        /// budget left behind by an earlier submission cannot leak into this one.
        /// </para>
        /// <para>
        /// ⚠ A budget only has teeth if something calls <see cref="CheckBudget"/> — the
        /// TimeoutRewriter injects it into loop bodies. Arming a deadline with no injection is
        /// what made the REPL path look protected while it was not (see ReplSessionManager).
        /// </para>
        /// </summary>
        public void SetTimeoutBudget(int seconds)
        {
            if (seconds <= 0) return;
            _timeoutSeconds = seconds;
            _executionDeadline = DateTime.Now.AddSeconds(seconds);
        }

        public static void CheckTimeout()
        {
            var ctx = Current.Value;
            if (ctx != null && DateTime.Now > ctx._executionDeadline)
            {
                throw new TimeoutException($"🛑 Script execution timed out after {ctx._timeoutSeconds} seconds. If this script needs more time, add SetExecutionTimeout(seconds) at the start of your script.");
            }
        }

        // ── MEMORY BUDGET ───────────────────────────────────────────────────────────────
        // ⚠⚠ WHAT THIS CANNOT DO, stated first (measured 2026-11-01). `new byte[2_000_000_000]`
        //   compiles to a single IL `newarr`. Nothing in-process can refuse it BEFORE it happens:
        //   the allocation belongs to the runtime, not to us, and CoreCLR has no per-AppDomain
        //   memory limit — the same wall that rules out a real sandbox (see ScriptSandbox.cs).
        //   Therefore:
        //     • an ACCUMULATING runaway (a loop appending 1 MB per pass) IS caught — at the top
        //       of the NEXT iteration, i.e. after one allocation too many but before the second;
        //     • a ONE-SHOT huge allocation is NOT prevented. It succeeds, and GC frees it later.
        //   This is a RUNAWAY GUARD, not a cap. Do not describe it as one.
        //   ⚠ The budget is measured as GROWTH over a baseline taken at execution start, not as
        //   an absolute heap figure, so a Revit model that is already large does not eat it.
        private long _memoryBaseline;
        private long _memoryBudgetBytes = 1_500_000_000; // 1.5 GB of GROWTH
        private int _budgetChecks;

        /// <summary>
        /// One injected statement per loop iteration: the wall-clock check on every pass, the
        /// memory sample on every 64th. Separate calls would put <c>GetTotalMemory</c> on a hot
        /// loop's critical path for no benefit.
        /// ⚠ 64, not 1024. A first draft sampled every 1024 passes, which is far too coarse to be
        /// useful: a loop adding 8 MB per pass reaches the 1.5 GB budget at iteration ~190 but the
        /// first sample would not happen until iteration 1024 — by then it has allocated 8 GB and
        /// the guard has prevented nothing. At 64, the worst overshoot is 64 x one pass's
        /// allocation, which is the granularity the budget is meant to have.
        /// </summary>
        public static void CheckBudget()
        {
            var ctx = Current.Value;
            if (ctx == null) return;

            if (DateTime.Now > ctx._executionDeadline)
            {
                throw new TimeoutException($"🛑 Script execution timed out after {ctx._timeoutSeconds} seconds. If this script needs more time, add SetExecutionTimeout(seconds) at the start of your script.");
            }

            if ((++ctx._budgetChecks & 0x3F) != 0) return;

            long growth = GC.GetTotalMemory(false) - ctx._memoryBaseline;
            if (growth > ctx._memoryBudgetBytes)
            {
                throw new OutOfMemoryException(
                    $"🛑 Script stopped after allocating {growth / (1024 * 1024)} MB of managed memory " +
                    $"(budget {ctx._memoryBudgetBytes / (1024 * 1024)} MB). A loop that allocates usually " +
                    "means a result is being accumulated that should be filtered or streamed instead.");
            }
        }

        private ICoreScriptContext _context;
        public Dictionary<string, object> Parameters { get; }
        public Dictionary<string, object> RawParameters { get; }
        public Dictionary<string, IEnumerable<object>> ResolutionPools { get; } = new Dictionary<string, IEnumerable<object>>();

        public Output Output { get; private set; }
        public IParameterHydrator Hydrator { get; }
        public Guid ExecutionId { get; } = Guid.NewGuid();

        public ExecutionGlobals(ICoreScriptContext context, Dictionary<string, object> parameters, Dictionary<string, object>? rawParameters = null)
        {
            _context = context;
            Parameters = parameters;
            RawParameters = rawParameters ?? parameters;
            Output = new Output(context);
            var revitResolver = new RevitObjectResolver(context.Doc);
            Hydrator = new ParameterHydrator(revitResolver);
        }

        public void UpdateContext(ICoreScriptContext context)
        {
            _context = context;
            Output = new Output(context);
            // Note: We don't update Hydrator/RevitResolver as they are tied to the Document, 
            // which doesn't change during a REPL session.
        }

        public static T Get<T>(string key)
        {
            if (Current.Value == null || !Current.Value.Parameters.TryGetValue(key, out var val) || val == null)
            {
                return default(T);
            }

            IEnumerable<object>? pool = null;
            if (Current.Value.ResolutionPools.TryGetValue(key, out var foundPool))
            {
                pool = foundPool;
            }

            return Current.Value.Hydrator.Hydrate<T>(key, val, pool);
        }

        public UIApplication? UIApp => _context.UIApp;
        public UIDocument? UIDoc => _context.UIDoc;
        public Document? Doc => _context.Doc;

        #region Output formatting

        /// <summary>
        /// The single renderer for "show me this value as text". Used by both the REPL's
        /// bare-expression output and <see cref="Println(object)"/>/<see cref="Print(object)"/>
        /// so the two paths can never drift.
        /// <para>
        /// A non-string <see cref="System.Collections.IEnumerable"/> becomes numbered rows —
        /// exactly the readable form a bare expression already gives, e.g.
        /// <c>GetElements("Walls").Take(3).Select(w =&gt; new { w.Id, w.Name }).ToList()</c>
        /// becomes "01 - Id = …, Name = …". Everything else keeps its ordinary
        /// <see cref="object.ToString"/>. Without this, a list printed via Println showed the
        /// CLR type name (List`1[&lt;&gt;f__AnonymousType…]) instead of its contents.
        /// </para>
        /// <para>
        /// ⚠ No "use .Table()" HELP text is emitted where output should otherwise be empty —
        /// output carries the value only, never unsolicited guidance. The truncation marker
        /// inside an actual list is part of the list's display, not such a hint.
        /// </para>
        /// </summary>
        internal static string FormatForDisplay(object? value)
        {
            if (value != null && !(value is string) && value is System.Collections.IEnumerable enumerable)
            {
                try
                {
                    var rows = new List<string>();
                    int count = 1;
                    const int maxItems = 50;

                    foreach (var item in enumerable)
                    {
                        if (count > maxItems)
                        {
                            rows.Add("... (output truncated. Use .Table() for full inspection)");
                            break;
                        }

                        if (item is Autodesk.Revit.DB.Element el)
                        {
                            rows.Add($"{count:D2} - {el.Name} ({el.Id.Value})");
                        }
                        else if (item != null)
                        {
                            string str = item.ToString().Trim();

                            // Anonymous types stringify as "{ A = 1, B = 2 }" — drop the braces.
                            if (str.StartsWith("{") && str.EndsWith("}"))
                                str = str.Substring(1, str.Length - 2).Trim();

                            rows.Add($"{count:D2} - {str}");
                        }
                        else
                        {
                            rows.Add($"{count:D2} - null");
                        }
                        count++;
                    }

                    return string.Join("\n", rows);
                }
                catch
                {
                    // A hostile / one-shot enumerable must never break printing — fall through
                    // to ToString below rather than throwing out of Println.
                }
            }

            return value?.ToString() ?? "";
        }

        #endregion

        public void Println(string message)
        {
            RecordOutput("text", message ?? "");
            _context.Println(message);
        }

        public void Println(object message)
        {
            var text = FormatForDisplay(message);
            RecordOutput("text", text);
            _context.Println(text);
        }

        public void Print(string message)
        {
            RecordOutput("text", message ?? "");
            _context.Print(message);
        }

        public void Print(object message)
        {
            var text = FormatForDisplay(message);
            RecordOutput("text", text);
            _context.Print(text);
        }

        public void LogError(string message)
        {
            _context.LogError(message);
        }


        // Visualization Globals
        public void Show(object data)
        {
            Output.Table(data);
        }

        public void Table(object data)
        {
            Output.Table(data);
        }

        /// <summary>
        /// Renders a table and says whether it may be truncated.
        /// <para>
        /// ⚠ <paramref name="capExempt"/> means "every row matters" — a PARAMETER SCHEMA, where
        /// the list is the answer. The MCP summariser shows all rows for these and keeps its
        /// first-N cap for element dumps and grouped aggregates. Pass <c>true</c> only for
        /// discovery output; a 5,000-row element dump exempted from the cap floods the prompt.
        /// </para>
        /// </summary>
        public void Table(object data, bool capExempt)
        {
            Output.Table(data, capExempt);
        }

        public void BarGraph(object data)
        {
            Output.BarGraph(data);
        }

        public void PieGraph(object data)
        {
            Output.PieGraph(data);
        }

        public void LineGraph(object data)
        {
            Output.LineGraph(data);
        }



        /// <summary>
        /// Runs <paramref name="action"/> in one Revit transaction and RETURNS what it did.
        /// </summary>
        /// <param name="name">The transaction name — it appears in Revit's Undo menu.</param>
        /// <param name="action">The edits, given the current document.</param>
        /// <returns>
        /// A <see cref="TxReport"/>. ⚠ Read <see cref="TxReport.RolledBack"/>: Revit answers a
        /// refused edit by ROLLING THE TRANSACTION BACK and returning a status rather than
        /// throwing, so a call that returns normally can still have changed nothing.
        /// </returns>
        public TxReport Transact(string name, Action<Document> action)
        {
            if (_context.IsReadOnly)
            {
                _context.Println($"⚠️ Skipping transaction '{name}' because execution is in Read-Only mode (e.g., computing parameter options).");
                return new TxReport
                {
                    Name = name,
                    Skipped = true,
                    SkipReason = "read-only mode (e.g. computing parameter options)"
                };
            }

            return Doc != null
                ? Tx.Transact(Doc, name, action)
                : new TxReport
                {
                    Name = name,
                    Skipped = true,
                    SkipReason = "there is no active document"
                };
        }

        /// <summary>
        /// Runs <paramref name="action"/> in one Revit transaction and RETURNS what it did.
        /// </summary>
        /// <param name="name">The transaction name — it appears in Revit's Undo menu.</param>
        /// <param name="action">The edits.</param>
        /// <returns>A <see cref="TxReport"/>. ⚠ Read <see cref="TxReport.RolledBack"/>.</returns>
        public TxReport Transact(string name, Action action)
        {
            if (_context.IsReadOnly)
            {
                _context.Println($"⚠️ Skipping transaction '{name}' because execution is in Read-Only mode (e.g., computing parameter options).");
                return new TxReport
                {
                    Name = name,
                    Skipped = true,
                    SkipReason = "read-only mode (e.g. computing parameter options)"
                };
            }

            return Doc != null
                ? Tx.Transact(Doc, name, action)
                : new TxReport
                {
                    Name = name,
                    Skipped = true,
                    SkipReason = "there is no active document"
                };
        }
    }

    /// <summary>
    /// Consolidates the confirmations of every mutating extension used in one submission.
    /// <para>
    /// Each mutator records a verb, how many elements it affected, how many it skipped and why;
    /// the host prints ONE line at the end of the run (via <see cref="ExecutionGlobals.FlushActions"/>)
    /// instead of letting a loop emit one near-identical line per element. Keyed by verb so a
    /// script that both deletes and sets still gets at most one line per kind of action.
    /// </para>
    /// </summary>
    internal sealed class ActionLedger
    {
        private sealed class Entry
        {
            public int Done;
            public int Skipped;
            public string? Failure;
            public readonly List<string> Reasons = new List<string>();
        }

        private readonly Dictionary<string, Entry> _entries =
            new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Record one mutator's result. Reasons are de-duplicated so 17 identical skips
        /// collapse to a single phrase in the summary.</summary>
        public void Record(string verb, int done = 0, int skipped = 0, string? failure = null,
                           string? reason = null)
        {
            if (string.IsNullOrWhiteSpace(verb)) return;
            if (!_entries.TryGetValue(verb, out var e))
                _entries[verb] = e = new Entry();
            e.Done += done;
            e.Skipped += skipped;
            if (!string.IsNullOrEmpty(failure)) e.Failure ??= failure;
            if (!string.IsNullOrEmpty(reason) && !e.Reasons.Contains(reason)) e.Reasons.Add(reason);
        }

        public bool Any => _entries.Count > 0;

        /// <summary>One line, e.g. "Delete: 12 element(s), 2 skipped (pinned)."</summary>
        public string Render()
        {
            var parts = new List<string>();
            foreach (var kv in _entries)
            {
                var e = kv.Value;
                var s = kv.Key + ": " + e.Done + " element(s)";
                if (e.Skipped > 0)
                {
                    s += ", " + e.Skipped + " skipped";
                    if (e.Reasons.Count > 0) s += " (" + string.Join(", ", e.Reasons) + ")";
                }
                if (!string.IsNullOrEmpty(e.Failure)) s += " — failed: " + e.Failure;
                s += ".";
                parts.Add(s);
            }
            return string.Join("  ", parts);
        }

        public void Clear() => _entries.Clear();
    }
}
