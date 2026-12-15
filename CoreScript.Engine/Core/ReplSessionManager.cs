using Microsoft.CodeAnalysis.Scripting;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Autodesk.Revit.DB;
using CoreScript.Engine.Globals;
using CoreScript.Engine.Context;
using CoreScript.Engine.Logging;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using System.Text.Json;

namespace CoreScript.Engine.Core
{
    public class ReplSessionManager
    {
        private class ReplSession
        {
            public ScriptState<object> State { get; set; }
            public ExecutionGlobals Globals { get; set; }
            public DateTime LastUsed { get; set; }
            /// <summary>The ScriptOptions the session's submissions compile with (references,
            /// imports, debug info). Kept so the trailing-`;` echo compiles the same way.</summary>
            public ScriptOptions Options { get; set; }
        }

        private static readonly Dictionary<string, ReplSession> _sessions = new Dictionary<string, ReplSession>();
        private static readonly object _lock = new object();

        /// <summary>
        /// The wall-clock budget for ONE REPL submission, in seconds.
        /// <para>
        /// ⚠⚠ WHY THIS IS SET HERE AND NOT LEFT TO THE FIELD DEFAULT. <see cref="ExecutionGlobals"/>
        /// defaults to 10 s, which is right for a compiled gallery tool but far too tight for an
        /// agent-written query over a real building. It must also stay UNDER the MCP's gRPC
        /// deadline (grpc_client.DEFAULT_TIMEOUT_S = 120 s) so the script is killed with a clear
        /// TimeoutException BEFORE the client gives up on the reply — otherwise the caller reports
        /// "Revit did not answer" while the script is still running, which is the misdiagnosis
        /// that deadline policy exists to prevent.
        /// </para>
        /// <para>
        /// ⚠ It is RE-APPLIED on every submission (see <see cref="ExecutionGlobals.SetTimeoutBudget"/>).
        /// The session's ExecutionGlobals outlives a single snippet, so without the reset one
        /// script's SetExecutionTimeout(1800) would silently become every later script's budget.
        /// A script that genuinely needs longer still calls SetExecutionTimeout at its first line.
        /// </para>
        /// </summary>
        public const int ReplTimeoutSeconds = 90;

        public static async Task<(bool isSuccess, string output, string error, List<string> structuredOutput)> ExecuteAsync(string code, string sessionId, ICoreScriptContext context, string licenseTier = "free")
        {
            var full = await ExecuteDetailedAsync(code, sessionId, context, licenseTier);
            return (full.isSuccess, full.output, full.error, full.structuredOutput);
        }

        /// <summary>
        /// Same as <see cref="ExecuteAsync"/> plus the ORDERED record of what the script emitted:
        /// <c>outputSequence</c> is the <see cref="ExecutionGlobals.OutputSequence"/> JSON
        /// (text and structured events in the order they happened) and <c>discardedValue</c> is
        /// set when the last statement was an expression ending in <c>;</c> whose value Roslyn
        /// discarded and that is therefore echoed here (2026-12-15). The 4-tuple overload is kept
        /// for callers that only want the classic result.
        /// </summary>
        public static async Task<(bool isSuccess, string output, string error, List<string> structuredOutput, string outputSequence, string? discardedValue)>
            ExecuteDetailedAsync(string code, string sessionId, ICoreScriptContext context, string licenseTier = "free")
        {
            try
            {
                LicenseContext.Tier = licenseTier;
                var lowerCode = code.Trim().ToLowerInvariant();

                // 1. Intercept Meta-Commands BEFORE any wrapping or session logic
                if (lowerCode == "reset" || lowerCode == "clear vars" || lowerCode == "reset vars")
                {
                    ResetSession(sessionId);
                    return (true, "REPL session reset. All variables cleared.", string.Empty, new List<string>(), string.Empty, null);
                }

                ReplSession session;
                string? outputSequence = null;
                lock (_lock)
                {
                    _sessions.TryGetValue(sessionId, out session);
                    if (session != null) session.LastUsed = DateTime.UtcNow;
                }

                if (lowerCode == "vars" || lowerCode == "list" || lowerCode == "list vars")
                {
                    if (session == null)
                    {
                        return (true, "No active variables. (Session is empty)", string.Empty, new List<string>(), string.Empty, null);
                    }

                    var vars = session.State.Variables;
                    if (!vars.Any())
                    {
                        return (true, "No active variables found in this session.", string.Empty, new List<string>(), string.Empty, null);
                    }

                    // Roslyn ScriptState keeps shadowed variables (var x = 5; var x = 12 creates two 'x' vars).
                    // We GroupBy name and take the Last() to only show the most recently defined value for each variable name.
                    var uniqueVars = vars.GroupBy(v => v.Name).Select(g => g.Last()).ToList();

                    var sb = new System.Text.StringBuilder();
                    sb.AppendLine("=== Active REPL Variables ===");
                    foreach (var v in uniqueVars)
                    {
                        string typeName = v.Type.Name;
                        string valStr = v.Value?.ToString() ?? "null";

                        // Truncate extremely long string values to avoid blowing up the console
                        if (valStr.Length > 200) valStr = valStr.Substring(0, 200) + "... [truncated]";

                        sb.AppendLine($"[{typeName}] {v.Name} = {valStr}");
                    }
                    return (true, sb.ToString().TrimEnd(), string.Empty, new List<string>(), string.Empty, null);
                }

                if (lowerCode.StartsWith("inspect ") && session != null)
                {
                    var varName = code.Trim().Substring(8).Trim();
                    var vars = session.State.Variables;
                    var targetVar = vars.LastOrDefault(v => v.Name == varName);
                    if (targetVar == null)
                    {
                        return (false, string.Empty, $"Variable '{varName}' not found in active session.", new List<string>(), string.Empty, null);
                    }

                    try
                    {
                        var json = JsonSerializer.Serialize(targetVar.Value, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = ExecutionGlobals.SerializerOptions.PropertyNamingPolicy, Converters = { new RevitElementConverterFactory(), new ElementIdConverter(), new DocumentConverter(), new XYZConverter(), new ParameterConverter(), new UnitValueConverter(), new UnitTextConverter() } });
                        return (true, json, string.Empty, new List<string>(), string.Empty, null);
                    }
                    catch (Exception ex)
                    {
                        return (false, string.Empty, $"Failed to inspect '{varName}': {ex.Message}", new List<string>(), string.Empty, null);
                    }
                }

                // --- Path-based Reference Gathering (via ScriptReferenceProvider) ---
                var revitRefs = Rewriters.ScriptReferenceProvider.GetRevitReferences("ReplSessionManager");
                var coreRefs = Rewriters.ScriptReferenceProvider.GetCoreReferences("ReplSessionManager");

                // Prepare script options
                var imports = Rewriters.ScriptReferenceProvider.GetImports(includeRevitSelection: true);
                var allRefs = coreRefs.Concat(revitRefs).ToList();
                // ⚠ TRANSACTION GRANULARITY — the ACCURATE, line-numbered check, run on the
                // REPL path too. It previously existed only on the tool path (CodeRunner), so
                // the MCP agent — which comes through HERE — saw only the MCP-side regex,
                // which warns whenever `foreach` and `.SetVal(` merely appear in the same
                // snippet. MEASURED 2026-10-29: a read-only loop plus a single write AFTER it
                // was reported as an unwrapped loop write — a false positive on correct code,
                // which teaches an agent to ignore the warning that matters.
                _ = TransactionGranularityAdvisory.Warn(context, code, sessionId);

                var options = ScriptOptions.Default
                    .WithReferences(allRefs)
                    .WithImports(imports)
                    // ⚠ WHY DEBUG INFO. A runtime exception's StackTrace carried NO file or
                    // line — Roslyn scripting emits no debug information by default — so a
                    // divide-by-zero reported "Attempted to divide by zero." and nothing else.
                    // That directly contradicted the tool descriptions, which promise error
                    // type, line number and suggested fix; only COMPILE errors had lines.
                    // MEASURED before the fix (2026-10-29):
                    //     STACK=[   at Submission#23.<<Initialize>>d__0.MoveNext()]
                    // With sequence points emitted the frame reads `in script:line N`, and the
                    // `#line 1 "script"` directive above makes N the USER's own line — the
                    // same coordinate system DiagnosticMapper uses for compile errors.
                    .WithEmitDebugInformation(true)
                    // ⚠⚠ THE SAME CAPABILITY BOUNDARY AS ScriptCompiler (2026-11-01). The
                    //   interactive REPL is a separate compile site, so it needs the resolvers
                    //   too: `#r` here would re-open every capability the reference set closed,
                    //   and a compile site that skips this is a bypass of ScriptSandbox.
                    .WithMetadataResolver(ScriptSandbox.NoReferences)
                    .WithSourceResolver(ScriptSandbox.NoLoads);

                // Inject pipeline tracking for all LINQ methods — semantic guard
                // first so name collisions that cannot accept tracking
                // (void/string returns like List<T>.Reverse() / string.Join)
                // are left untouched.
                //
                // ⚠⚠ PARSE-KIND MATCH (2026-10-29). This MUST parse with
                // SourceCodeKind.Script — the SAME kind SemanticTrackingGuard uses.
                // Previously this used default (Regular) kind, which wraps bare
                // top-level statements in error-recovery nodes whose SpanStart
                // positions differ from the Script-kind tree the guard parses. The
                // guard correctly identified StringBuilder.Append as "skip" via
                // ShouldSkip, but the skip entry's (SpanStart, "Append") never matched
                // the rewriter's node positions — so the rewriter wrapped it anyway
                // and the user got CS0411 TrackEnumerable<T> on legal code.
                //
                // With both on Script kind, the guard's tree and the rewriter's tree
                // have identical span positions for the same invocations, the skip set
                // matches, and name collisions are correctly left unwrapped.
                var syntaxTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(code,
                    new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(
                        languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest,
                        kind: Microsoft.CodeAnalysis.SourceCodeKind.Script));
                var replRoot = syntaxTree.GetRoot();
                var skipCalls = Rewriters.SemanticTrackingGuard.ComputeSkipCalls(replRoot, imports, allRefs);
                var pipelineRewriter = new Rewriters.PipelineTrackingRewriter(skipCalls);
                var rewrittenRoot = pipelineRewriter.Visit(replRoot);

                // Inject the timeout check into every loop body.
                // ⚠⚠ THIS WAS MISSING ON THE REPL PATH (found 2026-10-27). ScriptRewriter runs all
                //   three rewriters for the COMPILED-tool path, but this method ran only the
                //   pipeline one — so ExecutionGlobals.CheckTimeout() was never emitted into an
                //   agent snippet, the deadline armed by SetContext was never tested, and a
                //   `while (true) {}` from an MCP call ran to completion. Measured live: a 25 s
                //   loop returned normally, while calling CheckTimeout() by hand threw at 1 s —
                //   i.e. the mechanism worked and only the injection was absent.
                //   A timeout that is never checked is not a timeout: it is a comment.
                rewrittenRoot = new Rewriters.TimeoutRewriter().Visit(rewrittenRoot);

                code = rewrittenRoot.ToFullString();

                // Inject ScriptApi and resolve Parameter ambiguity, then RE-ANCHOR
                // THE LINE NUMBERING.
                //
                // ⚠ `#line 1 "script"` is not cosmetic. The two prepended using
                // lines used to push every diagnostic down by exactly 2 — measured
                // on five independent failures, every one +2 — so the engine told
                // its callers to look at the wrong line, and the single most
                // reported complaint about this engine was exactly that. With the
                // directive in place GetMappedLineSpan() returns the USER's line.
                //
                // The column cannot be fixed this way (a #line directive never
                // remaps columns, and the rewriter really did insert text at that
                // offset); DiagnosticMapper.MapReplDiagnostics subtracts the
                // injected wrapper prefix instead. Both are needed.
                string fullCode = "using static CoreScript.Engine.Globals.ScriptApi;" + CoreScript.Engine.Globals.ScriptSurface.StaticImportsLine + Environment.NewLine +
                                  "using Parameter = Autodesk.Revit.DB.Parameter;" + Environment.NewLine +
                                  "#line 1 \"script\"" + Environment.NewLine +
                                  code;

                // ── NO ALL-OR-NOTHING ENVELOPE — and this is a RULING, not an omission ────────
                // ⚠⚠ A TransactionGroup used to wrap every REPL submission that MIGHT write
                //   (the all-or-nothing envelope class, added 2026-10-29, REMOVED 2026-12-05 —
                //   `RETIRED.md` R17). It was closed because
                //   a script that wrote and then threw reported FAILURE while leaving its earlier
                //   writes in the model — "the caller is told it did not run and the model says
                //   otherwise". That defect is real, but the envelope was the wrong cure: it
                //   treated a REPORTING gap by changing the MODEL.
                //
                //   OPERATOR RULING (repeated 2026-12-05): "Every script shouldn't be wrapped by a
                //   transaction. Only write operations should be wrapped. The Transact global has
                //   the rollback built in … it is either all or nothing." A Transact IS the
                //   all-or-nothing unit; a submission is not a transaction.
                //
                //   ⚠⚠ And the envelope made the SAME script behave differently on the two
                //   channels — measured live 2026-12-05 with one script, both channels: the REPL
                //   answered "↩ ROLLED BACK — The model is unchanged", the gallery answered
                //   "⚠ COMMITTED WORK REMAINS … STILL IN THE MODEL". Both were truthful, but only
                //   because they were describing different engines. One engine now runs both.
                //
                //   The reporting gap is closed by the LEDGER instead: `Tx` records what this run
                //   actually committed, and the failure path below prints it. That is honest on
                //   both channels, and it does not quietly undo the user's work.
                //
                // ⚠ The ONE thing the envelope also caught is kept: a write attempted OUTSIDE any
                //   transaction can be partly applied by Revit and still throw (measured
                //   2026-10-29, WallType.Duplicate). That warning survives below, because it was
                //   never about the envelope — it is about Revit's own behaviour.

                if (session == null)
                {
                    // Intercept "vars" or "list" commands when no session exists
                    if (lowerCode == "vars" || lowerCode == "list" || lowerCode == "list vars")
                    {
                        return (true, "No active variables. (Session is empty)", string.Empty, new List<string>(), string.Empty, null);
                    }

                    // Start new session
                    var globals = new ExecutionGlobals(context, new Dictionary<string, object>(), new Dictionary<string, object>());
                    globals.SetTimeoutBudget(ReplTimeoutSeconds);

                    // ⚠⚠ CONFINEMENT BELONGS WITH THE CHANNEL, not with the caller's source
                    //   string — the same ruling as ThrowIfForbidden below. This is the REPL
                    //   channel: `System.IO` is refused outright (ScriptSandbox.ReplChannel), so
                    //   `ScriptApi.Files` is the ONLY way a snippet can touch a file, and it must
                    //   be the confined one. A second code channel that forgets this line gets
                    //   the permissive behaviour (see ExecutionGlobals.ConfineFileAccess).
                    globals.ConfineFileAccess = true;
                    globals.FileAccessRoot = ScriptApi.Files.DefaultRoot;

                    ExecutionGlobals.SetContext(globals);
                    try
                    {
                        // Create a loader aware of our isolated ALC to prevent Roslyn from
                        // loading a second copy of CoreScript.Engine into its own LoadContext.
                        var loader = new Microsoft.CodeAnalysis.Scripting.Hosting.InteractiveAssemblyLoader();
                        var currentAlc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(ReplSessionManager).Assembly);
                        if (currentAlc != null)
                        {
                            foreach (var asm in currentAlc.Assemblies)
                            {
                                try { loader.RegisterDependency(asm); } catch { }
                            }
                        }

                        // NO globals: parameter — avoids cross-ALC type cast.
                        // Context is accessible via ScriptApi (using static) + ExecutionGlobals.SetContext.
                        var script = CSharpScript.Create(fullCode, options, assemblyLoader: loader);

                        // ⚠⚠ THE CAPABILITY CHECK — AND THIS IS THE PATH THAT MATTERS (2026-11-01).
                        //   MEASURED LIVE: `mcp_core/tools.py` calls `execute_repl` for BOTH MCP
                        //   tools, and `execute_repl` lands here — NOT in ScriptCompiler. A check
                        //   placed only in ScriptCompiler never ran for a single agent snippet,
                        //   and a probe proved it: `typeof(string).AssemblyQualifiedName` executed
                        //   successfully through the agent path while the "hardened" build was
                        //   installed. The reference set still refused `Process` (CS1069), which
                        //   is why the hole was invisible from the outside.
                        //   ⚠ It is unconditional, and ScriptCompiler carries the SAME call:
                        //   forge generates gallery scripts and runs them through execute_script
                        //   (forge_core/engine.py:200, source=AGENT_SOURCE), so that path is an
                        //   agent path too. OPERATOR RULING (2026-11-01): the protection belongs
                        //   to the CODE, not to who runs it — so it is NOT gated on the source
                        //   string the way the text scan is.
                        //   ⚠⚠ PLUS the channel-scoped refusals (2026-11-01, measured): this
                        //   channel additionally refuses System.IO. A file a snippet creates
                        //   outlives the run — C:\ProgramData\Autodesk\Revit\Addins\2025 grants
                        //   Users (CI)(WD) so a planted .addin loads at the NEXT launch — and a
                        //   file it reads comes back through tool output to the model provider.
                        //   That is a CHANNEL distinction (structural entry point), not a trust
                        //   decision about the caller: execute_script keeps file access because
                        //   RoomFinishUpdater needs it. See ScriptSandbox.ReplChannel.
                        ScriptSandbox.ThrowIfForbidden(script, ScriptSandbox.ReplChannel);

                        var state = await script.RunAsync();
                        session = new ReplSession { State = state, Globals = globals, LastUsed = DateTime.UtcNow, Options = options };
                    }
                    finally
                    {
                        // ⚠ ONE write-summary line, printed AFTER all transactions and OUTSIDE
                        //   them (2026-12-15). Mutators recorded into the ledger instead of
                        //   printing from inside a transaction; do this while Current is still
                        //   set so the line also lands in output_sequence in the right order.
                        globals.FlushActions();
                        context.PipelineDiagnostics = new List<int>(globals.PipelineDiagnostics);
                        ExecutionGlobals.ClearContext();
                    }

                }
                else
                {
                    // Intercept "vars" or "list" commands for an active session

                    if (lowerCode == "clear vars" || lowerCode == "reset" || lowerCode == "reset vars")
                    {
                        ResetSession(sessionId);
                        return (true, "REPL session reset. All variables cleared.", string.Empty, new List<string>(), string.Empty, null);
                    }

                    if (lowerCode.StartsWith("inspect "))
                    {
                        var varName = code.Trim().Substring(8).Trim();
                        var vars = session.State.Variables;
                        var targetVar = vars.LastOrDefault(v => v.Name == varName);
                        if (targetVar == null)
                        {
                            return (false, string.Empty, $"Variable '{varName}' not found in active session.", new List<string>(), string.Empty, null);
                        }

                        try
                        {
                            var json = JsonSerializer.Serialize(targetVar.Value, new JsonSerializerOptions { WriteIndented = true, PropertyNamingPolicy = ExecutionGlobals.SerializerOptions.PropertyNamingPolicy, Converters = { new RevitElementConverterFactory(), new ElementIdConverter(), new DocumentConverter(), new XYZConverter(), new ParameterConverter(), new UnitValueConverter(), new UnitTextConverter() } });
                            return (true, json, string.Empty, new List<string>(), string.Empty, null);
                        }
                        catch (Exception ex)
                        {
                            return (false, string.Empty, $"Failed to inspect '{varName}': {ex.Message}", new List<string>(), string.Empty, null);
                        }
                    }

                    if (lowerCode == "vars" || lowerCode == "list" || lowerCode == "list vars")
                    {
                        var vars = session.State.Variables;
                        if (!vars.Any())
                        {
                            return (true, "No active variables found in this session.", string.Empty, new List<string>(), string.Empty, null);
                        }

                        // Roslyn ScriptState keeps shadowed variables (var x = 5; var x = 12 creates two 'x' vars).
                        // We GroupBy name and take the Last() to only show the most recently defined value for each variable name.
                        var uniqueVars = vars.GroupBy(v => v.Name).Select(g => g.Last()).ToList();

                        var sb = new System.Text.StringBuilder();
                        sb.AppendLine("=== Active REPL Variables ===");
                        foreach (var v in uniqueVars)
                        {
                            string typeName = v.Type.Name;
                            string valStr = v.Value?.ToString() ?? "null";

                            // Truncate extremely long string values to avoid blowing up the console
                            if (valStr.Length > 200) valStr = valStr.Substring(0, 200) + "... [truncated]";

                            sb.AppendLine($"[{typeName}] {v.Name} = {valStr}");
                        }
                        return (true, sb.ToString().TrimEnd(), string.Empty, new List<string>(), string.Empty, null);
                    }

                    // Continue existing session
                    session.Globals.UpdateContext(context);
                    session.Globals.PipelineDiagnostics.Clear();
                    // Output events are PER SUBMISSION — the globals object lives as long as the
                    // REPL session, so without this a second snippet would carry the first
                    // snippet's text/tables in its output_sequence.
                    session.Globals.OutputSequence.Clear();
                    session.Options = options;
                    // ⚠ Reset the budget per submission — see ReplTimeoutSeconds. Without this, a
                    //   script that called SetExecutionTimeout(1800) would raise the limit for
                    //   every later snippet in the same REPL session.
                    session.Globals.SetTimeoutBudget(ReplTimeoutSeconds);
                    ExecutionGlobals.SetContext(session.Globals);

                    try
                    {
                        // ⚠⚠ THE CHECK MUST BE HERE TOO (2026-11-01). The `if` branch above runs
                        //   only for the FIRST snippet of a session; every later one continues an
                        //   existing Roslyn state. A check on the Create path alone therefore
                        //   protects exactly ONE call per session — and the MCP reuses a single
                        //   session id, so that would have been the first call only.
                        //   `ContinueWith` builds the CHAINED submission (a variable defined in an
                        //   earlier snippet still resolves, so nothing is refused for being
                        //   unknown), and the result is compiled only to obtain the verdict.
                        ScriptSandbox.ThrowIfForbidden(
                            session.State.Script.ContinueWith(fullCode, options),
                            ScriptSandbox.ReplChannel);

                        session.State = await session.State.ContinueWithAsync(fullCode, options);
                    }
                    finally
                    {
                        // ⚠ ONE write-summary line for the whole submission, outside the
                        //   transaction — see the Create funnel above. Flush BEFORE snapshotting
                        //   output_sequence so the summary appears after the script's own prints.
                        session.Globals.FlushActions();
                        context.PipelineDiagnostics = new List<int>(session.Globals.PipelineDiagnostics);
                        // Snapshot the ordered output events BEFORE the globals are cleared.
                        outputSequence = session.Globals.OutputSequenceJson();
                        ExecutionGlobals.ClearContext();
                    }
                }

                lock (_lock)
                {
                    _sessions[sessionId] = session;
                    PruneSessions();
                }

                // --- Structured Output Capture ---
                var structuredOutput = new List<string>();
                var contextType = context.GetType();
                var logProp = contextType.GetProperty("StructuredOutputLog") ?? contextType.GetProperty("ShowOutputLog");
                if (logProp != null)
                {
                    var log = logProp.GetValue(context) as System.Collections.IEnumerable;
                    if (log != null)
                    {
                        foreach (var item in log)
                        {
                            structuredOutput.Add(item is string s ? s : JsonSerializer.Serialize(item, ExecutionGlobals.SerializerOptions));
                        }
                    }
                }

                // Collect Println output (e.g. from Println calls in the script)
                var printLog = string.Join(Environment.NewLine, context.PrintLog);

                // Process the return value of the expression
                var retVal = session.State.ReturnValue;
                var output = string.Empty;

                string? unprintableList = null;
                if (retVal != null)
                {
                    bool hasStructuredOutput = structuredOutput.Count > 0;
                    bool isEnumerable = retVal is System.Collections.IEnumerable && !(retVal is string);

                    // If a UI component like .Table() was generated, don't dump the raw data to the console too
                    if (hasStructuredOutput && isEnumerable)
                    {
                        output = string.Empty;
                    }
                    // If it's a raw collection, print a truncated list instead of massive JSON blocks.
                    else if (isEnumerable)
                    {
                        try
                        {
                            var list = new List<string>();
                            int count = 1;
                            int maxItems = 50;

                            foreach (var item in (System.Collections.IEnumerable)retVal)
                            {
                                if (count > maxItems)
                                {
                                    list.Add($"... (output truncated. Use .Table() for full inspection)");
                                    break;
                                }

                                if (item is Autodesk.Revit.DB.Element el)
                                {
                                    list.Add($"{count:D2} - {el.Name} ({el.Id.Value})");
                                }
                                else if (item != null)
                                {
                                    string str = item.ToString().Trim();

                                    // Remove ugly curly braces from anonymous types
                                    if (str.StartsWith("{") && str.EndsWith("}"))
                                    {
                                        str = str.Substring(1, str.Length - 2).Trim();
                                    }

                                    list.Add($"{count:D2} - {str}");
                                }
                                else
                                {
                                    list.Add($"{count:D2} - null");
                                }
                                count++;
                            }

                            output = string.Join("\n", list);
                        }
                        catch
                        {
                            output = retVal.ToString();
                        }
                    }
                    // For primitives, strings, and standard objects, use default ToString
                    else
                    {
                        // ⚠ A LIST OF ROWS PRINTED ITS TYPE NAME (2026-12-15, live finding):
                        //   `w.GeometrySummary()` returned "System.Collections.Generic.List`1[System.Object]"
                        //   and `Println(GeometrySummary())` did the same. The default ToString of a
                        //   list says nothing; say what it is and how to see the rows.
                        var listHint = ExecutionGlobals.DescribeUnprintableCollection(retVal);
                        if (listHint != null) { unprintableList = listHint; output = listHint; }
                        else
                        {
                            output = retVal.ToString();
                            // ⚠ A RETURN VALUE THAT IS ONLY A TYPE NAME (2026-12-15, live finding):
                            //   `w.GeometrySummary()` (no Println) came back as
                            //   "System.Collections.Generic.List`1[System.Object]" — the default
                            //   Object.ToString of a List — because a List is not treated as a
                            //   collection above. A value that is literally its own type name says
                            //   nothing to the caller; replace it with the same hint.
                            var printed = output ?? string.Empty;
                            if (printed.Length > 0 && printed == retVal.GetType().FullName)
                            {
                                var hint = ExecutionGlobals.DescribeUnprintableCollection(
                                    retVal is System.Collections.IList ? retVal : null);
                                if (hint != null) { unprintableList = hint; output = hint; }
                            }
                        }
                    }
                }

                // ⚠ A TRAILING EXPRESSION ENDING IN `;` (2026-12-15). Roslyn scripting returns
                //   the value of a final expression ONLY when it has no semicolon:
                //   `GetElements("Walls").Count()` → 198, but `GetElements("Walls").Count();`
                //   → ReturnValue == null, and the agent saw `Pipeline: [198]` with no number —
                //   which reads as "it printed nothing" or "zero". The value was computed and
                //   thrown away by the language, not by us. Echo it (and say why) so the
                //   common mistake is visible instead of silent.
                // ⚠⚠ THE SAME DECLARATION IS NOT A VALUE (2026-12-15, live finding). A
                //   submission that only DECLARES something — `var w = GetElements("Walls");` —
                //   also returns ReturnValue == null with no output, and the caller saw the
                //   bare `Pipeline: [198]` (or nothing). The echo block below is guarded by
                //   "the last statement is a pure expression ending in ';'", which a
                //   declaration is not, so it never fired and never said why. Say it plainly.
                string? discardedValue = null;
                string? declaredName = null;
                if (retVal == null && string.IsNullOrEmpty(output))
                {
                    var discarded = _TryEvalDiscardedTrailingExpression(code, session, options, out var discardedError, out var discardedTrailingPure);
                    if (discarded != null)
                    {
                        discardedValue = discarded;
                        output = discarded
                            + Environment.NewLine
                            + "↳ (the last statement ended with ';', so C# discards an expression's value — "
                            + "drop the ';' to have it returned, or Println(...) it)";
                    }
                    else if (discardedError == "declaration")
                    {
                        // ⚠ NOT re-run — the declaration already executed. Name the variable(s)
                        //   it created, and say how to see the value.
                        declaredName = _DeclaredNamesOfLastStatement(code);
                        if (!string.IsNullOrEmpty(declaredName))
                        {
                            output = $"↳ nothing was returned: the last statement only DECLARES {declaredName} — "
                                   + "a declaration has no value. Use it on its own line ("
                                   + $"{declaredName}.Count() or {declaredName}.Table()), or Println(...) it.";
                        }
                    }
                    else if (discardedTrailingPure && !string.IsNullOrEmpty(discardedError))
                    {
                        // ⚠ THE ECHO CAN BE UNABLE TO RE-EVALUATE A PURE CHAIN (2026-12-15, live
                        //   finding): `GetElements("Walls").Count();` is syntactically pure, but
                        //   ContinueWith on the rewritten pipeline chain returns no value here,
                        //   so the value-echo path stays silent while `Pipeline: [198]` is shown.
                        //   The DIAGNOSIS is still certain — the trailing ';' discarded the value —
                        //   so say that without pretending to know the number. Never re-run and
                        //   never guess a value.
                        output = "↳ the last statement ended with ';', so C# discarded its value — "
                               + "drop the ';' to have it returned, or Println(...) it.";
                    }
                    else if (!string.IsNullOrEmpty(discardedError))
                    {
                        // The trailing statement is not a pure expression (an assignment, a
                        // call with side effects). Never run it twice: say nothing.
                    }
                }

                // Build the pipeline diagnostics line (appended after the main output)
                var diags = context.PipelineDiagnostics;
                var pipelineLine = string.Empty;
                if (diags != null && diags.Count > 0)
                {
                    var diagTokens = diags.Select(d => d switch
                    {
                        -1 => "chart",
                        -2 => "table",
                        -3 => "✓",
                        -4 => "✗",
                        -5 => "⊘", // a filter received zero elements from the previous stage
                        _ => d.ToString()
                    });
                    pipelineLine = "Pipeline: [" + string.Join(" → ", diagTokens) + "]";
                }

                // Combine: printLog, return value, pipeline diagnostics
                var parts = new List<string>();
                if (!string.IsNullOrEmpty(printLog))
                    parts.Add(printLog);
                if (!string.IsNullOrEmpty(output))
                    parts.Add(output);
                if (!string.IsNullOrEmpty(pipelineLine) && ExecutionGlobals.ShowPipeline)
                    parts.Add(pipelineLine);

                var finalOutput = string.Join(Environment.NewLine, parts);

                return (true, finalOutput, string.Empty, structuredOutput, outputSequence ?? string.Empty, discardedValue);
            }
            catch (Microsoft.CodeAnalysis.Scripting.CompilationErrorException cex)
            {
                // A compile error is the ONE thing the caller most needs to be
                // accurate, so it is reported in the user's own coordinates rather
                // than in the text the engine actually compiled. `code` here is the
                // REWRITTEN submission, which is what MapReplDiagnostics needs to
                // locate (and subtract) the injected wrapper prefixes.
                LicenseContext.Reset();
                // A compile error means NOTHING executed: nothing to undo, and nothing for the
                // ledger to report — it stays empty because no transaction ever began.
                var mapped = DiagnosticMapper.MapReplDiagnostics(cex.Diagnostics, code, InjectedPreludeLines);
                string detail = mapped.Count > 0
                    ? string.Join(Environment.NewLine, mapped.Select(m => m.ToString()))
                    : cex.Message;
                string message = DiagnosticMapper.WithFailureMarker(
                    "Compilation Failed:" + Environment.NewLine + detail);
                FileLogger.LogError($"[REPL] Compile error: {message}");
                return (false, string.Empty, message, new List<string>(), string.Empty, null);
            }
            catch (Exception ex)
            {
                LicenseContext.Reset();
                FileLogger.LogError($"[REPL] Error: {ex.Message}");

                // ⚠ A runtime failure must name the line, because the tool descriptions say
                // it does. `ex.Message` alone ("Attempted to divide by zero.") sends the
                // caller hunting through a snippet it cannot see. See WithEmitDebugInformation
                // above for why the frame only became available once debug info was emitted.
                // ⚠ The locator lives in DiagnosticMapper now (2026-12-05): the gallery path
                // needs the same answer, and two copies of a coordinate rule drift.
                string where = DiagnosticMapper.DescribeRuntimeLocation(ex);
                string message = string.IsNullOrEmpty(where)
                    ? ex.Message
                    : ex.Message + Environment.NewLine + where;

                // ⚠⚠ THE FAILURE MUST DESCRIBE THE MODEL, NOT JUST THE EXCEPTION — and it is now
                //    the SAME paragraph the gallery prints, because it is the same engine.
                //    ⚠ Before 2026-12-05 this path said "↩ ROLLED BACK — the model is unchanged",
                //    because a TransactionGroup envelope really had undone everything. The
                //    envelope is gone (see the ruling above), so the honest answer is what the
                //    ledger says: which transactions committed and are STILL IN THE MODEL.
                string committed = Tx.DescribeCommittedThisRun();
                if (!string.IsNullOrEmpty(committed))
                    message += Environment.NewLine + Environment.NewLine + committed;

                // ⚠ KEPT FROM THE ENVELOPE ERA, because it was never about the envelope: a write
                //   attempted OUTSIDE any transaction can be partly applied by Revit and still
                //   throw (measured 2026-10-29 — WallType.Duplicate left a copy behind while the
                //   reply said "The model is unchanged"). The ledger cannot see such a write, so
                //   this is the one case where the model may have changed with nothing to report.
                if (LooksLikeOutsideTransaction(ex.Message))
                {
                    message += Environment.NewLine + Environment.NewLine
                             + "⚠ BUT the call that failed ran OUTSIDE any transaction. Revit can apply part of such a"
                             + " call and still throw, so THE MODEL MAY HAVE CHANGED. Verify before continuing"
                             + " — and wrap raw Revit API writes in Transact(\"…\", () => …).";
                }

                message = DiagnosticMapper.WithFailureMarker(message);

                FileLogger.LogError($"[REPL] Error location: {(string.IsNullOrEmpty(where) ? "<no script frame>" : where.Trim())}");
                FileLogger.LogError($"[REPL] Committed before the failure: {(string.IsNullOrEmpty(committed) ? "<nothing>" : committed.Trim())}");
                return (false, string.Empty, message, new List<string>(), string.Empty, null);
            }
        }

        /// <summary>
        /// Lines this class prepends to every submission. DiagnosticMapper
        /// subtracts them to map a diagnostic back onto the user's own line.
        /// </summary>
        private const int InjectedPreludeLines = 2;

        private const int MAX_SESSIONS = 40;

        private static void PruneSessions()
        {
            // Every unique session id holds a Roslyn ScriptState (all compiled
            // state + assemblies). MCP servers that use a fresh id per call can
            // accumulate unbounded sessions otherwise — evict the least-recently
            // used once we pass the cap so memory stays bounded.
            if (_sessions.Count <= MAX_SESSIONS) return;
            var evict = _sessions.OrderBy(kv => kv.Value.LastUsed)
                                 .Take(_sessions.Count - MAX_SESSIONS)
                                 .Select(kv => kv.Key).ToList();
            foreach (var k in evict)
            {
                _sessions.Remove(k);
                FileLogger.Log($"[REPL] Pruned idle session '{k}' (memory cap {MAX_SESSIONS}).");
            }
        }

        public static void ResetSession(string sessionId)
        {
            lock (_lock)
            {
                if (_sessions.ContainsKey(sessionId))
                {
                    _sessions.Remove(sessionId);
                    FileLogger.Log($"[REPL] Session '{sessionId}' reset.");
                }
            }
        }

        /// <summary>
        /// The verbs that can change the model. Used ONLY as a cheap pre-filter so a
        /// read-only submission never opens a TransactionGroup — a false NEGATIVE costs
        /// atomicity (the behaviour before this existed), never correctness, because the
        /// group only wraps; it does not perform the writes.
        /// </summary>
        private static readonly string[] WriteVerbs =
        {
            // Paracore methods (auto-transacted)
            "SetVal", "SetNum", "SetParam", "SetTypeVal", "SetTypeNum",
            "Delete(", "Hide(", "Unhide(", "Isolate(",
            "Transact(", "NewType", "SwapSymbol",
            // Raw Revit API write verbs — NOT auto-transacted, but they CAN change the
            // model. If we miss one, MightWrite returns false, the TransactionGroup never
            // opens, and RollbackNow never runs — so a failed raw-API write gets the raw
            // exception with NO rollback sentence at all. That is worse than a false
            // positive on MightWrite.
            "Duplicate(", "Wall.Create(", "doc.Create.", "NewFamilyInstance(",
            // ⚠ "Transaction(" covers `new Transaction(`, `new Autodesk.Revit.DB.Transaction(`
            //   AND `new SubTransaction(` (which ends with it). The old entry was
            //   "new Transaction", which missed every QUALIFIED form — and a script that
            //   opened a raw qualified transaction around raw `p.Set(...)` calls matched no
            //   verb at all, so it ran with no envelope. Measured 2026-10-29.
            "Transaction(", "TransactionGroup(",
            "MoveElement", "ChangeTypeId", "set_Parameter",
        };

        /// <summary>
        /// Comment bodies and string/char literal CONTENTS, blanked with spaces so every
        /// offset and line number survives. Mirrors <c>strip_code_noise</c> in
        /// <c>mcp_core/tool_helpers.py</c>.
        ///
        /// <para>
        /// ⚠⚠ WHY A SUBSTRING FILTER NEEDS THIS (2026-10-29). <see cref="WriteVerbs"/> is an
        /// <c>IndexOf</c> scan over the raw source, so the WORD "SetVal" inside a comment or a
        /// string opened a <c>TransactionGroup</c> with nothing in it. "A false positive only
        /// costs an empty group" was the justification for erring wide, and it is still the
        /// right trade for a real verb — but a verb in PROSE is not a false positive that buys
        /// any safety, it is noise that opens and commits a group on a query.
        /// </para>
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex _codeNoise =
            new System.Text.RegularExpressions.Regex(
                @"@""(?:[^""]|"""")*""|""(?:\\.|[^""\\\n])*""|'(?:\\.|[^'\\\n])*'|//[^\n]*|/\*.*?\*/",
                System.Text.RegularExpressions.RegexOptions.Singleline |
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static string StripCodeNoise(string code)
        {
            if (string.IsNullOrEmpty(code)) return code ?? string.Empty;
            return _codeNoise.Replace(code, m =>
                System.Text.RegularExpressions.Regex.Replace(m.Value, @"[^\n]", " "));
        }

        /// <summary>
        /// The trailing-expression echo (2026-12-15). When the submission produced no
        /// <c>ReturnValue</c> and no printed output, and its LAST non-trivia statement is an
        /// expression statement that ends with <c>;</c>, C# discarded the expression's value.
        /// This evaluates the expression WITHOUT its semicolon against the session state so
        /// the caller can see the number it computed (<c>GetElements("Walls").Count();</c>).
        /// <para>
        /// ⚠ NEVER runs anything that could have a side effect: only expressions with no
        /// invocation of user methods, no assignment, no <c>++</c>/<c>--</c>, no <c>new</c> of a
        /// Revit type, no object creation with arguments, and no lambda/query operators whose
        /// delegates call script methods are accepted. Anything else returns null with
        /// <paramref name="error"/> set, and the caller stays silent — re-running a write
        /// statement to "show its value" would be far worse than showing nothing.
        /// </para>
        /// </summary>
        private static string? _TryEvalDiscardedTrailingExpression(string code, ReplSession session, ScriptOptions options, out string error, out bool pure)
        {
            pure = false;
            error = string.Empty;
            if (session == null || string.IsNullOrWhiteSpace(code)) return null;

            Microsoft.CodeAnalysis.SyntaxNode root;
            try { root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(code).GetRoot(); }
            catch { error = "parse"; return null; }

            var last = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>().LastOrDefault();
            if (last == null) { error = "no-statement"; return null; }
            // ⚠ A DECLARATION (`var w = …;`) or a local function is not an expression — and it
            //   is the OTHER silent case: nothing is returned and nothing is printed. Flag it
            //   so the caller can say "nothing was returned: this only declares w" instead of
            //   leaving the agent with `Pipeline: [198]` and no hint.
            if (last.Statement is Microsoft.CodeAnalysis.CSharp.Syntax.LocalDeclarationStatementSyntax
                || last.Statement is Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax)
            { error = "declaration"; return null; }
            var exprStmt = last.Statement as Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax;
            if (exprStmt == null) { error = "not-expression-statement"; return null; }
            // Only a statement whose own semicolon is the trailing token of the submission is a
            // "forgot to drop the ;" case. `x.Count(); Console.WriteLine("hi");` is not.
            var lastToken = root.GetLastToken();
            if (!lastToken.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.SemicolonToken)) { error = "no-trailing-semicolon"; return null; }

            var expr = exprStmt.Expression;
            if (!IsSideEffectFreeExpression(expr)) { error = "not-pure"; return null; }
            pure = true;

            // ⚠ The expression must be the WHOLE submission. `var x = 1; x.ToString();` would
            //   otherwise re-run `var x = 1;` against a session state that ALREADY has `x` from
            //   the first run (CS0128 / duplicate declaration), and any earlier statement would
            //   run a second time. The common case is a one-line `GetElements("Walls").Count();`.
                var first = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>().FirstOrDefault();
            if (first != last) { error = "not-sole-statement"; return null; }
            // ⚠ A submission that ALREADY emitted output (a table via `.Table();`, a Println)
            //   is not silent: the caller sees the table or the printed line. The echo exists
            //   for the case that looked blank. Do not re-run the chain to repeat a table the
            //   caller already got. (Measured 2026-12-15: `GetElements("Walls").Count();` was
            //   silent, while `.Take(2).Table();` rendered its table and was fine without a
            //   note — and the table's own pipeline line is not a reason to skip the echo:
            //   the pipeline line is appended AFTER this block.)
            try
            {
                var seqNow = ExecutionGlobals.Current.Value?.OutputSequence;
                if (seqNow != null && seqNow.Count > 0) { error = "already-emitted"; return null; }
            }
            catch { }

            // Strip the trailing semicolon (and trailing whitespace after it) only.
            var trimmedEnd = code.TrimEnd();
            if (!trimmedEnd.EndsWith(";")) { error = "no-trailing-semicolon"; return null; }
            var stripped = trimmedEnd.Substring(0, trimmedEnd.Length - 1);

            int seqCountBeforeEcho = 0;
            int diagCountBeforeEcho = 0;
            try
            {
                seqCountBeforeEcho = ExecutionGlobals.Current.Value?.OutputSequence.Count ?? 0;
                diagCountBeforeEcho = ExecutionGlobals.Current.Value?.PipelineDiagnostics.Count ?? 0;
            }
            catch { }
            try
            {
                // Same ScriptOptions the original submission compiled with (references, imports,
                // #r, usings) — rebuilding a default set would drop the session's own setup.
                var opts = options ?? session.Options;
                // Compile the chained submission first so a non-compiling expression never runs.
                // ⚠⚠ THE PREFIX MUST BE RE-ATTACHED (2026-12-15, live failure). The original
                //   submission compiled fullCode = "using static ScriptApi; … #line 1" + code,
                //   which is what makes bare GetElements(...)/Table()/Println(...) resolve.
                //   Compiling the BARE stripped text here gave CS0103 "GetElements does not
                //   exist", swallowed into `error`, so the echo fired only for self-contained
                //   expressions like "abc".ToUpper() and never for GetElements(...).Count();
                //   — the exact case it exists for.
                var strippedWithPrelude = "using static CoreScript.Engine.Globals.ScriptApi;" + CoreScript.Engine.Globals.ScriptSurface.StaticImportsLine + Environment.NewLine +
                                          "using Parameter = Autodesk.Revit.DB.Parameter;" + Environment.NewLine +
                                          stripped;
                var chained = session.State.Script.ContinueWith(strippedWithPrelude, opts);
                var diags = chained.Compile();
                if (diags.Any(d => d.Severity == DiagnosticSeverity.Error)) { error = "compile"; return null; }
                var state = session.State.ContinueWithAsync(strippedWithPrelude, opts).GetAwaiter().GetResult();
                var val = state.ReturnValue;
                if (val == null) { error = "null"; return null; }
                return val.ToString();
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name;
                return null;
            }
            finally
            {
                // ⚠ The echo is a side evaluation of the caller's own expression. Any output
                //   event it caused (none should — the expression is pure — but a property
                //   getter could print) is removed so the run's ordered sequence is exactly
                //   what the original submission emitted.
                // ⚠⚠ THE ECHO MUST NOT LEAVE ITS OWN PIPELINE MARKS BEHIND (2026-12-15, live
                //   finding). The echo runs the rewritten chain (`TrackSource(GetElements(...)).Count()`),
                //   whose wrappers append stage counts to PipelineDiagnostics. Before this the
                //   diagnostics were NOT restored, so `GetElements("Walls").Count();` echoed 198 and
                //   the pipeline line read `Pipeline: [198 → 198]` — the source counted twice.
                //   Restore the list to exactly what the original (discarded) run recorded.
                try
                {
                    var seq = ExecutionGlobals.Current.Value?.OutputSequence;
                    if (seq != null && seq.Count > seqCountBeforeEcho)
                        seq.RemoveRange(seqCountBeforeEcho, seq.Count - seqCountBeforeEcho);
                    var diags = ExecutionGlobals.Current.Value?.PipelineDiagnostics;
                    if (diags != null)
                    {
                        if (diags.Count > diagCountBeforeEcho)
                            diags.RemoveRange(diagCountBeforeEcho, diags.Count - diagCountBeforeEcho);
                        else if (diags.Count < diagCountBeforeEcho)
                            for (int i = diags.Count; i < diagCountBeforeEcho; i++) diags.Add(-999);
                    }
                }
                catch { }
            }
        }

        /// <summary>
        /// Names the variable(s) the last statement of <paramref name="code"/> declared, or ""
        /// when it declared none. Used only for the "nothing was returned" hint.
        /// </summary>
        private static string _DeclaredNamesOfLastStatement(string code)
        {
            try
            {
                var root = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(code ?? "").GetRoot();
                var last = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.GlobalStatementSyntax>().LastOrDefault();
                if (last?.Statement is Microsoft.CodeAnalysis.CSharp.Syntax.LocalDeclarationStatementSyntax decl)
                {
                    var names = decl.Declaration.Variables.Select(v => v.Identifier.ValueText)
                        .Where(n => !string.IsNullOrEmpty(n)).ToList();
                    if (names.Count > 0) return string.Join(", ", names);
                }
                if (last?.Statement is Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax fn)
                    return fn.Identifier.ValueText + "(...)";
            }
            catch { }
            return string.Empty;
        }

        /// <summary>
        /// Conservative purity check for <see cref="_TryEvalDiscardedTrailingExpression"/>.
        /// Allows property/indexer reads, literals, unary/binary/ternary/coalesce operators,
        /// casts, member access, element access, <c>typeof</c>/<c>default</c>/<c>sizeof</c>/<c>nameof</c>,
        /// parenthesised expressions and a LINQ chain of well-known pure operators.
        /// Rejects: assignments, increments/decrements, <c>new</c> with arguments, method calls
        /// that are not on the pure-operator allow-list (any user method could write), lambdas
        /// and anonymous methods (they may call user methods), <c>await</c>, <c>throw</c>,
        /// <c>switch</c> expressions with side effects, and interpolation holes that contain a
        /// rejected expression.
        /// </summary>
        private static bool IsSideEffectFreeExpression(Microsoft.CodeAnalysis.SyntaxNode node)
        {
            if (node == null) return false;
            foreach (var n in node.DescendantNodesAndSelf())
            {
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.AssignmentExpressionSyntax) return false;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.PrefixUnaryExpressionSyntax p
                    && (p.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreIncrementExpression)
                        || p.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PreDecrementExpression))) return false;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.PostfixUnaryExpressionSyntax q
                    && (q.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostIncrementExpression)
                        || q.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.PostDecrementExpression))) return false;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousFunctionExpressionSyntax) return false;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.AwaitExpressionSyntax) return false;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.ThrowExpressionSyntax) return false;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.BaseObjectCreationExpressionSyntax) return false;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.StackAllocArrayCreationExpressionSyntax) return false;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.ArrayCreationExpressionSyntax) return false;
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.ObjectCreationExpressionSyntax oc)
                {
                    // `new T()` with no arguments is harmless; `new T(a, b)` could run a ctor with effects.
                    if (oc.ArgumentList != null && oc.ArgumentList.Arguments.Count > 0) return false;
                    if (oc.Initializer != null) return false;
                }
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.ImplicitObjectCreationExpressionSyntax ioc)
                {
                    if (ioc.ArgumentList != null && ioc.ArgumentList.Arguments.Count > 0) return false;
                    if (ioc.Initializer != null) return false;
                }
                if (n is Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax inv
                    && !IsPureOperatorInvocation(inv)) return false;
            }
            return true;
        }

        /// <summary>The method names whose invocation cannot mutate model or script state.
        /// A member call on an arbitrary expression is only pure if the name is one of these
        /// read-only LINQ/enumerable/string operators AND none of its arguments contain a
        /// non-pure expression (checked by the caller's walk over all descendants).</summary>
        private static readonly HashSet<string> PureOperators = new HashSet<string>(StringComparer.Ordinal)
        {
            "Count", "Any", "All", "First", "FirstOrDefault", "Last", "LastOrDefault",
            "Single", "SingleOrDefault", "ElementAt", "ElementAtOrDefault", "Sum", "Average",
            "Min", "Max", "Contains", "IndexOf", "ToArray", "ToList", "ToDictionary", "ToHashSet",
            // ⚠ Paracore aggregates and table helpers that only READ. SumParam/GroupByParam are
            //   in the list so `GetElements("Walls").SumParam("Area", "m2");` echoes its total
            //   instead of printing nothing. (2026-12-15, live finding.)
            "SumParam", "GroupByParam", "WhereParam", "OrderByParam",
            "Select", "SelectMany", "OrderBy", "OrderByDescending", "ThenBy", "ThenByDescending",
            "GroupBy", "Distinct", "Skip", "Take", "SkipWhile", "TakeWhile", "Reverse", "Concat",
            "Union", "Intersect", "Except", "Zip", "Cast", "OfType", "DefaultIfEmpty", "SequenceEqual",
            "Equals", "GetHashCode", "GetStr", "GetNum", "GetVal", "GetNumInternal", "GetStrInternal",
            "GetValInternal", "GetInt", "HasParam", "HasValue", "IsNull", "IsEmpty", "ToString", "Trim",
            "ToLower", "ToUpper", "Substring", "StartsWith", "EndsWith", "Replace", "Split", "Join",
            "Format", "FormatUnit", "OutputUnit", "InputUnit", "GetType", "IsAssignableFrom",
            "IsInstanceOfType", "Add", "CompareTo", "Compare", "Round", "Floor", "Ceiling", "Abs",
            "Pow", "Sqrt", "TryParse", "Parse", "ToDouble", "ToInt32", "ToInt64", "ToDecimal",
            "Table", "CombinedParams", "BuiltInParams", "InstanceParams", "TypeParams", "Peek",
            "Find", "FindAll", "Exists", "TrueForAll", "GetValueOrDefault", "Keys", "Values",
            "GetEnumerator", "MoveNext", "Current", "GetValue", "IsNullOrEmpty", "IsNullOrWhiteSpace",
            "Concat", "Append", "Prepend", "Range", "Repeat", "Empty", "Singleton", "GetCategory", "GetName",
            "GetElement", "GetElements", "Doc", "Value", "Name", "Id", "Length", "Level", "Category",
            // ⚠⚠ THE PIPELINE WRAPPERS ARE PURE (2026-12-15, live finding). `code` here is the
            //   REWRITTEN submission, so `GetElements("Walls").Count();` arrives as
            //   `…ExecutionGlobals.TrackSource(GetElements("Walls")).Count();`. TrackSource /
            //   TrackEnumerable / TrackSingle were NOT in PureOperators, so the purity check
            //   returned "not-pure" for every pipeline chain and the echo never fired for the
            //   exact case it exists for. They only append a stage count and pass the value
            //   through (and the count is restored in the finally block), so they are pure.
            "TrackSource", "TrackEnumerable", "TrackSingle",
            // Parameter reads that are pure by construction
            "AsValueString", "AsDouble", "AsInteger", "AsString", "AsElementId",
            "GetUnitTypeId", "GetFormatOptions", "GetDisplayUnitType", "GetUnits",
            "GetNumInternal", "GetParameter", "LookupParameter", "get_Parameter",
            // String/collection helpers
            "StringBuilder", "AddRange", "RemoveAll", "ToCharArray", "CopyTo", "PadLeft", "PadRight",
            // Object reads
            "Compare", "ReferenceEquals", "GetHashCode", "IsValueType", "IsEnum", "IsPrimitive",
            // ScriptApi pure helpers
            "FormatValueOnly", "_unitToken", "_displayUnit", "_projectUnitToken", "_numericParamDisplay",
            "IsKind", "Is", "DescendantNodes", "DescendantNodesAndSelf", "OfType", "GetLastToken",
            // Enum/Type helpers
            "GetTypeId", "GetTypeName", "GetName", "GetCategory", "IsBuiltIn",
            // Null-safe / conversion helpers
            "Convert", "ChangeType", "ToString", "ToInt", "ToLong", "ToFloat",
        };

        private static bool IsPureOperatorInvocation(Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax inv)
        {
            // `x.Foo(...)` → name of the invoked member; `Foo(...)` → identifier name.
            string name;
            if (inv.Expression is Microsoft.CodeAnalysis.CSharp.Syntax.MemberAccessExpressionSyntax ma)
                name = ma.Name.Identifier.ValueText;
            else if (inv.Expression is Microsoft.CodeAnalysis.CSharp.Syntax.IdentifierNameSyntax id)
                name = id.Identifier.ValueText;
            else if (inv.Expression is Microsoft.CodeAnalysis.CSharp.Syntax.MemberBindingExpressionSyntax mb)
                name = mb.Name.Identifier.ValueText;
            else
                return false;
            return PureOperators.Contains(name);
        }

        private static bool MightWrite(string code)
        {
            if (string.IsNullOrEmpty(code))
                return false;
            string scanned = StripCodeNoise(code);
            for (int i = 0; i < WriteVerbs.Length; i++)
            {
                if (scanned.IndexOf(WriteVerbs[i], StringComparison.Ordinal) >= 0)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// True when Revit refused a modification because no transaction was open.
        ///
        /// ⚠ Deliberately a MESSAGE test, not a type test: Revit raises plain
        /// <see cref="Autodesk.Revit.Exceptions.ArgumentException"/>-family exceptions with
        /// this wording, and the engine has no other signal that a call escaped every transaction.
        /// A false positive costs one cautious sentence on a failure that was already a
        /// failure; a false negative costs a false all-clear.
        /// ⚠ It outlived the all-or-nothing envelope (removed 2026-12-05, `RETIRED.md` R17) because
        /// it was never about the envelope: Revit applies part of an outside-transaction call and
        /// then throws, and the ledger cannot see a write that no Transact ever owned.
        /// </summary>
        private static bool LooksLikeOutsideTransaction(string message)
        {
            if (string.IsNullOrEmpty(message))
                return false;
            return message.IndexOf("outside of transaction", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("outside a transaction", StringComparison.OrdinalIgnoreCase) >= 0
                || message.IndexOf("outside of a transaction", StringComparison.OrdinalIgnoreCase) >= 0;
        }


    }
}
