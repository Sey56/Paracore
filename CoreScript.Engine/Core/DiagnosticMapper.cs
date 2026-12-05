using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace CoreScript.Engine.Core
{
    /// <summary>
    /// Maps compilation diagnostics from the combined script back to original source files
    /// using #line directives, and deduplicates errors.
    /// </summary>
    public class DiagnosticMapper
    {
        /// <summary>
        /// Adds the single failure marker shared by the REPL and gallery channels.
        /// Some engine exceptions already open with ❌, so prefixing unconditionally
        /// produces "❌ ❌ …" — a fault measured live 2026-12-05.
        /// </summary>
        public static string WithFailureMarker(string message)
        {
            if (string.IsNullOrEmpty(message)) return message;
            return message.StartsWith("❌", StringComparison.Ordinal)
                ? message
                : "❌ " + message;
        }

        private class LineMapping
        {
            public int CombinedLineNumber { get; set; }
            public string SourceFileName { get; set; } = string.Empty;
            public int SourceLineNumber { get; set; }
        }

        public class MappedDiagnostic
        {
            public string FileName { get; set; } = string.Empty;
            public int Line { get; set; }
            public int Column { get; set; }
            public string ErrorId { get; set; } = string.Empty;
            public string Message { get; set; } = string.Empty;
            public DiagnosticSeverity Severity { get; set; }

            public override string ToString()
            {
                return $"{FileName}({Line},{Column}): {(Severity == DiagnosticSeverity.Error ? "error" : "warning")} {ErrorId}: {Message}";
            }

            public override int GetHashCode()
            {
                return HashCode.Combine(FileName, Line, ErrorId);
            }

            public override bool Equals(object? obj)
            {
                return obj is MappedDiagnostic other
                    ? FileName == other.FileName &&
                           Line == other.Line &&
                           ErrorId == other.ErrorId
                    : false;
            }
        }

        /// <summary>
        /// Maps diagnostics to source files using Roslyn's native mapping and deduplicates them.
        /// </summary>
        /// <param name="diagnostics">Diagnostics from the compilation.</param>
        /// <param name="combinedCode">
        /// A FALLBACK for the text that was compiled, used only when no diagnostic carries a
        /// syntax tree. The physical lines <see cref="InjectedWrapperShiftAt"/> reads come from
        /// the tree Roslyn actually compiled, because that is the only text whose line numbers
        /// agree with the ones in the diagnostic — see the note in the body.
        /// ⚠ Unlike <see cref="MapReplDiagnostics"/>, which is handed the rewritten submission
        /// with NO prelude and therefore indexes by the MAPPED line, this one indexes by the
        /// RAW line. The two are not interchangeable — see the note there.
        /// </param>
        public static List<MappedDiagnostic> MapAndDeduplicate(
            IEnumerable<Diagnostic> diagnostics,
            string combinedCode)
        {
            var all = (diagnostics ?? Enumerable.Empty<Diagnostic>()).ToList();

            // ⚠⚠ INDEX BY THE TEXT ROSLYN ACTUALLY COMPILED, NOT BY THE CALLER'S COPY
            //   (measured 2026-12-05, on the operator's own TestScript).
            //   `ScriptCompiler.CreateScript` prepends TWO lines — two `using`s — to whatever it
            //   is handed, so a raw line number is always relative to a text two lines longer
            //   than the `finalScriptCode` that `CodeRunner` still holds at catch time. Indexing
            //   the caller's string with it read the line ABOVE the one carrying the injected
            //   wrapper, found no prefix there, subtracted nothing, and reported
            //   `TestScript.cs(5,92)` for an error at column 35 — i.e. THE SAME SYMPTOM SURVIVED
            //   fixing the prefix list, because the prefix was being looked for on the wrong
            //   physical line. Probed end to end through the real construction: the 91-character
            //   line sits at finalScriptCode line 9 and Roslyn reports raw line 11.
            //   The tree that produced the diagnostic is the only text whose line numbers are
            //   self-consistent with the diagnostic, so it wins. `combinedCode` remains the
            //   fallback for a diagnostic that carries no tree (a `#error`, a command-line one).
            var compiledText = FirstSourceText(all) ?? combinedCode;

            // Normalise the line endings ONCE, exactly as MapReplDiagnostics does: the shift is
            // computed by scanning one physical line, and a stray \r would be counted as a
            // character of injected text.
            var lines = (compiledText ?? string.Empty).Replace("\r\n", "\n").Split('\n');

            var mapped = all
                .Where(d => d.Severity == DiagnosticSeverity.Error || d.Severity == DiagnosticSeverity.Warning)
                .Select(d => MapNative(d, lines))
                .ToList();

            // Deduplicate based on (FileName, Line, ErrorId, Message)
            return mapped
                .GroupBy(m => new { m.FileName, m.Line, m.ErrorId, m.Message })
                .Select(g => g.First())
                .OrderBy(m => m.FileName)
                .ThenBy(m => m.Line)
                .ToList();
        }

        /// <summary>
        /// The text of the syntax tree behind the first LOCATED diagnostic, or null when none of
        /// them has one.
        ///
        /// ⚠ <b>Never throws.</b> This runs inside a failure path; an exception here would
        /// replace the real diagnostic with a reporting error.
        /// </summary>
        private static string? FirstSourceText(List<Diagnostic> diagnostics)
        {
            foreach (var d in diagnostics)
            {
                var tree = d.Location.SourceTree;
                if (tree == null)
                    continue;
                try { return tree.GetText().ToString(); }
                catch { }
            }
            return null;
        }

        /// <summary>
        /// Maps ONE diagnostic. The LINE comes from the mapped span (so <c>#line</c> gives the
        /// user's file and line), while the COLUMN always comes from the raw span and is then
        /// pulled back past any injected wrapper on that physical line.
        ///
        /// ⚠ A <c>#line</c> directive remaps the LINE and never the COLUMN — Roslyn's own
        ///   contract, and the reason the two halves of the coordinate are taken from different
        ///   spans. Using the mapped column here is what produced column 92 for an error that
        ///   sits at column 35 of the user's own line.
        /// </summary>
        private static MappedDiagnostic MapNative(Diagnostic diagnostic, string[] compiledLines)
        {
            var mappedSpan = diagnostic.Location.GetMappedLineSpan();
            var rawSpan = diagnostic.Location.GetLineSpan();

            // If Roslyn found a #line mapping, use it. Otherwise fall back to unmapped.
            bool isMapped = mappedSpan.HasMappedPath;
            var pos = isMapped ? mappedSpan.StartLinePosition : rawSpan.StartLinePosition;
            string path = isMapped ? mappedSpan.Path : (rawSpan.Path ?? "Unknown");

            // We use 1-indexed lines/columns for user display
            int line = pos.Line + 1;
            int column = rawSpan.StartLinePosition.Character + 1;

            // ⚠ Indexed by the RAW line: compiledLines is the text as compiled, so only the raw
            //   line number addresses the line that actually carries the injected prefix.
            int rawLine = rawSpan.StartLinePosition.Line + 1;
            if (compiledLines != null && rawLine >= 1 && rawLine <= compiledLines.Length)
                column -= InjectedWrapperShiftAt(compiledLines[rawLine - 1], column);

            return new MappedDiagnostic
            {
                FileName = System.IO.Path.GetFileName(path),
                Line = line,
                Column = Math.Max(1, column),
                ErrorId = diagnostic.Id,
                Message = diagnostic.GetMessage(),
                Severity = diagnostic.Severity
            };
        }

        /// <summary>
        /// The engine's own prefixes, injected in front of the user's text on the SAME physical
        /// line: a tracking wrapper around every pipeline call (<c>PipelineTrackingRewriter</c>),
        /// and the budget check at the head of every loop body (<c>TimeoutRewriter</c>).
        /// </summary>
        private static readonly string[] InjectedWrapperPrefixes =
        {
            "CoreScript.Engine.Globals.ExecutionGlobals.TrackEnumerable(",
            "CoreScript.Engine.Globals.ExecutionGlobals.TrackSingle(",
            "CoreScript.Engine.Globals.ExecutionGlobals.TrackSource(",
            // ⚠⚠ THE BUDGET CHECK (added 2026-12-05, MEASURED). TimeoutRewriter prepends
            //   `CheckBudget();` to the first statement of every loop body and block-bodied
            //   lambda, with NO newline after it — so on that line the user's own code starts
            //   57 characters late. This entry was missing, which made every diagnostic on an
            //   injected line report a column 57 too high: a gallery tool with a missing `;` at
            //   user column 35 reported column 92, one past the end of a 34-character line.
            //   A column beyond the end of the line is worse than no column — the MCP's caret
            //   annotator refuses to draw one, so the quoted source line was silently dropped.
            //   ⚠ It is a STATEMENT, not a call prefix: the trailing `;` is part of the text and
            //   the user's indentation follows it, so the length subtracted is the whole literal.
            "CoreScript.Engine.Globals.ExecutionGlobals.CheckBudget();",
        };

        /// <summary>
        /// Total length of injected wrapper text sitting BEFORE
        /// <paramref name="oneBasedColumn"/> on <paramref name="line"/> — i.e. how far
        /// the column has to be pulled back to land in the user's own coordinates.
        ///
        /// ⚠ EVERY wrapper before the column counts, not only the one the column
        /// happens to land inside. A diagnostic that is inside a wrapped call but
        /// PAST the prefix used to get no correction at all — measured 2026-10-08:
        /// a typo at user column 28 was reported at column 87, off by exactly the
        /// 59 characters of `CoreScript.Engine.Globals.ExecutionGlobals.TrackEnumerable(`.
        /// Nested wrappers on one line must SUM, not replace: two of them shifted a
        /// column by 118.
        ///
        /// A column landing INSIDE a prefix is pulled back to that wrapper's start,
        /// since that is the boundary of the user's own expression.
        /// </summary>
        private static int InjectedWrapperShiftAt(string line, int oneBasedColumn)
        {
            if (string.IsNullOrEmpty(line)) return 0;
            int col = oneBasedColumn - 1;   // 0-based
            int shift = 0;

            foreach (var prefix in InjectedWrapperPrefixes)
            {
                int from = 0;
                while (true)
                {
                    int at = line.IndexOf(prefix, from, StringComparison.Ordinal);
                    if (at < 0 || at >= col) break;

                    if (at + prefix.Length <= col)
                    {
                        shift += prefix.Length;          // wholly before the column
                        from = at + prefix.Length;
                    }
                    else
                    {
                        shift += col - at;               // column is inside this wrapper
                        break;                           // at most one occurrence can contain it
                    }
                }
            }
            return shift;
        }

        /// <summary>
        /// Renders REPL compilation diagnostics in the coordinate space of the
        /// user's own submission.
        ///
        /// The text the REPL compiles is not the text the user typed.
        /// <c>ReplSessionManager</c> prepends two <c>using</c> lines, and
        /// <c>PipelineTrackingRewriter</c> injects
        /// <c>CoreScript.Engine.Globals.ExecutionGlobals.Track…(</c> in front of
        /// every tracked call. Roslyn reports against THAT text, so one diagnostic
        /// can be wrong three ways at once:
        /// <list type="bullet">
        /// <item>the line is high by <paramref name="injectedLines"/> — measured on
        /// five independent failures, every one exactly +2;</item>
        /// <item>a diagnostic on a wrapped call lands on the engine's wrapper, so
        /// the column points into
        /// <c>CoreScript.Engine.Globals.ExecutionGlobals.TrackEnumerable(</c>
        /// (column 44) instead of at the user's expression (column 1);</item>
        /// <item>diagnostics inside the injected prelude are not the user's code at
        /// all and must not be shown as if they were.</item>
        /// </list>
        /// This maps all three away, then deduplicates.
        /// </summary>
        /// <param name="diagnostics">Diagnostics from the REPL compilation.</param>
        /// <param name="rewrittenCode">
        /// The submission AFTER PipelineTrackingRewriter — needed to locate the
        /// injected wrapper prefixes so their length can be subtracted.
        /// </param>
        /// ⚠ PRELUDE-FREE. This method is handed the rewritten submission WITHOUT the injected
        /// <c>using</c> lines, so its line array is indexed by the MAPPED (user) line.
        /// <see cref="MapAndDeduplicate"/> is handed the whole compiled file WITH the prelude and
        /// indexes by the RAW line instead. Same shift, two different indices — do not unify
        /// them without moving the prelude with it.
        /// <param name="injectedLines">Lines <c>ReplSessionManager</c> prepends.</param>
        public static List<MappedDiagnostic> MapReplDiagnostics(
            IEnumerable<Diagnostic> diagnostics,
            string rewrittenCode,
            int injectedLines)
        {
            var lines = (rewrittenCode ?? string.Empty).Replace("\r\n", "\n").Split('\n');

            return diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error
                            || d.Severity == DiagnosticSeverity.Warning)
                .Select(d =>
                {
                    var mappedSpan = d.Location.GetMappedLineSpan();
                    var rawSpan = d.Location.GetLineSpan();

                    // A `#line` directive remaps the LINE but never the COLUMN, so
                    // the two are deliberately taken from different spans: the line
                    // honours #line when present and otherwise undoes the prepended
                    // usings, while the column always comes from the raw text so the
                    // injected-wrapper prefix can be located and subtracted.
                    bool lineMapped = mappedSpan.HasMappedPath;
                    int line = lineMapped
                        ? mappedSpan.StartLinePosition.Line + 1
                        : rawSpan.StartLinePosition.Line + 1 - injectedLines;

                    int column = rawSpan.StartLinePosition.Character + 1;
                    if (line >= 1 && line <= lines.Length)
                        column -= InjectedWrapperShiftAt(lines[line - 1], column);

                    return new MappedDiagnostic
                    {
                        FileName = "script",
                        Line = line,
                        Column = Math.Max(1, column),
                        ErrorId = d.Id,
                        Message = d.GetMessage(),
                        Severity = d.Severity
                    };
                })
                .Where(m => m.Line >= 1)   // anything inside the injected prelude
                .GroupBy(m => new { m.FileName, m.Line, m.Column, m.ErrorId, m.Message })
                .Select(g => g.First())
                .OrderBy(m => m.Line)
                .ThenBy(m => m.Column)
                .ToList();
        }

        /// <summary>
        /// The FIRST stack frame that names the USER'S script, rendered for a human, or empty
        /// when the trace carries no script frame.
        ///
        /// <para>
        /// ⚠ <b>First, not deepest.</b> Frames below the script are engine internals
        /// (<c>ScriptApi</c>, <c>Tx</c>, <c>SetVal</c>) and name no line the caller wrote —
        /// reporting one of those would be a line number that is technically real and
        /// practically useless. The frame that matters is the caller's own call site.
        /// </para>
        /// <para>
        /// ⚠⚠ <b>WHICH FRAMES COUNT — the host, not the path.</b> A frame is the caller's only
        /// if it is inside a Roslyn SCRIPT submission, and Roslyn names that type
        /// <c>Submission#0</c>. Measured on all three paths — the REPL, a gallery source run, and
        /// the compiled-assembly run — the script frame reads
        /// <c>at Submission#0.&lt;&lt;Initialize&gt;&gt;d__0.MoveNext() in TestScript.cs:line 3</c>.
        /// Engine frames never are: they belong to <c>CoreScript.Engine.*</c> types.
        /// <para>
        /// ⚠⚠ <b>The earlier rule tested the PATH and was wrong (corrected 2026-12-05, measured
        /// on the INSTALLED build).</b> It refused a document containing a colon, on the premise —
        /// stated here — that "engine frames always carry an absolute path". They do not: the
        /// engine is built with a <c>&lt;PathMap&gt;</c>, so its PDB stores
        /// <c>Paracore\Core\ScriptExecutor.cs</c> and the frame is
        /// <c>in Paracore\Core\ScriptExecutor.cs:line 19</c> — no colon to refuse. Measured live:
        /// a script that threw at line 2 was reported as <b>"at your line 19"</b>, an accusation
        /// against a line the caller never wrote. The submission test cannot be defeated by a
        /// build setting, because it is a property of the HOST rather than of a file name.
        /// ⚠ If Roslyn ever renames the submission type this returns empty — no line, which is
        /// safe — instead of a wrong line, which is not.
        /// </para>
        /// <para>
        /// ⚠ <b>Never throws.</b> This runs inside the failure path; an exception here would
        /// replace the real error with a reporting error.
        /// </para>
        /// </summary>
        public static string DescribeRuntimeLocation(Exception ex)
        {
            try
            {
                var trace = ex?.StackTrace;
                if (string.IsNullOrEmpty(trace))
                    return string.Empty;

                foreach (var raw in trace.Split('\n'))
                {
                    var frame = raw.Trim();
                    if (frame.Length == 0)
                        continue;

                    // ⚠⚠ See the note above: the discriminator is the SUBMISSION, never the shape
                    //   of the document name. An empty document (`in :line 2`) is still the
                    //   caller's frame and must be accepted — refusing it is what let the engine's
                    //   own line be reported instead.
                    if (frame.IndexOf("Submission#", StringComparison.Ordinal) < 0)
                        continue;

                    var m = System.Text.RegularExpressions.Regex.Match(
                        frame,
                        @"in\s+(?<doc>.*?):\s*line\s+(?<line>\d+)\s*$",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    if (!m.Success)
                        continue;

                    // ⚠⚠ A LAMBDA FRAME REPORTS ITS OPENING LINE, NOT THE FAILING STATEMENT
                    //   (measured live 2026-11-06, Revit 2027, operator report: "Base Offset is
                    //   mentioned at line 10 in the REPL playground... so the numbering is
                    //   confusing").
                    //   Roslyn emits the delegate as `<>c.<<Initialize>>b__N_M`, and that
                    //   method's sequence point is the line the lambda STARTS on. Probed
                    //   directly: with the failing `.Select(dr => new { … dr.GetNum(…) })`
                    //   closing the `new` on line 4 and the call on line 7, the trace read
                    //   `in script:line 4` — and top-level code in the same submission
                    //   (`d__0.MoveNext() in script:line 2`) was correct, so this is NOT a
                    //   prelude/offset error and cannot be fixed by subtracting a constant.
                    //   Saying "at your line 4" then accuses a line the caller did not write
                    //   anything wrong on. Name it as the lambda it is: the exception text
                    //   above already names the exact call.
                    bool inLambdaFrame =
                        frame.IndexOf("<>c", StringComparison.Ordinal) >= 0
                        || System.Text.RegularExpressions.Regex.IsMatch(frame, @"b__\d+_\d+");

                    return inLambdaFrame
                        ? "  in the lambda starting at your line " + m.Groups["line"].Value
                          + " — the failing call is named above."
                        : "  at your line " + m.Groups["line"].Value + " — the script stopped here.";
                }

                return string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
