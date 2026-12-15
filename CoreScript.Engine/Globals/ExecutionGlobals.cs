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
        /// Pipeline stage diagnostics — each stage of a fluent chain appends its item count.
        /// Positive N = N items at this stage. 0 = empty. -1 = chart, -2 = table.
        /// -3 = write success (✓), -4 = write failure (✗).
        /// E.g. [0] means GetElements returned 0. [5, 3, -1] = 5 elements, 3 groups, chart.
        /// [500, 50, -3, -3] = 500 walls, 50 filtered, two successful SetParams.
        /// </summary>
        public List<int> PipelineDiagnostics { get; } = new List<int>();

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

        /// <summary>Text events recorded so far, in order — used to echo a discarded value.</summary>
        internal static List<string> TextEvents()
        {
            var list = new List<string>();
            var seq = Current.Value?.OutputSequence;
            if (seq == null) return list;
            foreach (var ev in seq)
            {
                if (ev is object[] pair && pair.Length == 2 && (pair[0] as string) == "text")
                    list.Add(pair[1]?.ToString() ?? "");
            }
            return list;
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
        /// </summary>
        public static void TrackPipeline(int diagnostic)
        {
            Current.Value?.PipelineDiagnostics.Add(diagnostic);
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
            if (!pe.AlreadyTracked)
            {
                TrackPipeline(pe.Count);
                pe.AlreadyTracked = true;
            }
            return pe;
        }

        /// <summary>
        /// Injected by PipelineTrackingRewriter after intermediate LINQ methods (Where, Select, OrderBy, etc.).
        /// Materializes the enumerable, pushes the count to PipelineDiagnostics,
        /// and returns the materialized list for further chaining.
        /// Idempotent: if the source is an AlreadyTracked PipelineEnumerable, returns it as-is.
        /// </summary>
        public static IEnumerable<T> TrackEnumerable<T>(IEnumerable<T> source)
        {
            if (source is PipelineEnumerable<T> pe && pe.AlreadyTracked)
                return pe;

            var list = source.ToList();
            TrackPipeline(list.Count);
            return list;
        }

        /// <summary>
        /// Ordered-chain overload — overload resolution picks this one when the
        /// wrapped call is OrderBy/OrderByDescending, keeping the static type
        /// IOrderedEnumerable&lt;T&gt; so a following .ThenBy() still compiles
        /// (the IEnumerable overload erased it and broke ThenBy with CS1061).
        /// Materializes once, tracks the count, and returns an ordered snapshot.
        /// </summary>
        public static IOrderedEnumerable<T> TrackEnumerable<T>(IOrderedEnumerable<T> source)
        {
            var list = source.ToList();
            TrackPipeline(list.Count);
            return new OrderedSnapshot<T>(list);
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
        /// Injected by PipelineTrackingRewriter after terminal LINQ methods (First, Last, Single, etc.).
        /// Pushes 1 (or 0 for null results) to PipelineDiagnostics and passes the item through.
        /// </summary>
        public static T TrackSingle<T>(T item)
        {
            TrackPipeline(item == null ? 0 : 1);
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

        public void Println(string message)
        {
            RecordOutput("text", message ?? "");
            _context.Println(message);
        }

        public void Println(object message)
        {
            var text = message?.ToString() ?? "";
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
            var text = message?.ToString() ?? "";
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
}
