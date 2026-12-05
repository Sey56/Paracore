using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Scripting;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CoreScript.Engine.Logging;
using CoreScript.Engine.Core.Rewriters;

namespace CoreScript.Engine.Core
{
    public class ScriptCompiler : IScriptCompiler
    {
        public Script<object> CreateScript(string code, string scriptName)
        {
            // ⚠⚠ THE CAPABILITY BOUNDARY — see ScriptSandbox. Harden() refuses `#r` and `#load`
            //   so the reference set cannot be re-opened at compile time, and ThrowIfForbidden()
            //   refuses a snippet that NAMES a machine capability (process, network, registry,
            //   native code, reflection). This is the compile-time half; the MCP's text scan is
            //   the other half, and it is a filter, not a boundary.
            var options = ScriptSandbox.Harden(GetScriptOptions(scriptName));
            // Inject ScriptApi parity and resolve Parameter ambiguity
            string fullCode = "using static CoreScript.Engine.Globals.ScriptApi;" + CoreScript.Engine.Globals.ScriptSurface.StaticImportsLine + Environment.NewLine +
                              "using Parameter = Autodesk.Revit.DB.Parameter;" + Environment.NewLine +
                              code;

            // Create a loader that is aware of assemblies in our isolated ALC.
            // Without this, Roslyn's default loader only sees Default context assemblies,
            // causing "Script context is not available" when running inside the shim.
            var loader = new Microsoft.CodeAnalysis.Scripting.Hosting.InteractiveAssemblyLoader();
            var currentAlc = AssemblyLoadContext.GetLoadContext(typeof(ScriptCompiler).Assembly);
            if (currentAlc != null)
            {
                foreach (var asm in currentAlc.Assemblies)
                {
                    try { loader.RegisterDependency(asm); } catch { }
                }
            }

            var script = CSharpScript.Create(fullCode, options, assemblyLoader: loader);

            // ⚠⚠ THE SEMANTIC CHECK IS HERE **AND** IN ReplSessionManager — both, unconditionally.
            //   Two gRPC entry points reach the compiler, and NEITHER is "the human one":
            //     execute_repl   → ReplSessionManager   (mcp_core/tools.py, both MCP tools)
            //     execute_script → CodeRunner → HERE     (paracore-forge/forge_core/engine.py:200,
            //                                             source=AGENT_SOURCE)
            //   A gallery script IS agent-generated code — forge writes it — and an earlier
            //   version of this comment claimed the opposite. OPERATOR RULING (2026-11-01): the
            //   protection belongs to the CODE, not to who runs it, so it is not gated on the
            //   caller's source string the way the text scan is.
            //   ⚠ The consequence, stated plainly: a hand-written gallery tool that spawns a
            //   process or touches the registry is refused too. That is the intended trade — the
            //   capability set is the product's boundary, not a per-caller setting.
            ScriptSandbox.ThrowIfForbidden(script);
            return script;
        }


        public string GetCodeHash(string code)
        {
            if (string.IsNullOrEmpty(code))
            {
                return string.Empty;
            }

            using (var sha = SHA256.Create())
            {
                var bytes = Encoding.UTF8.GetBytes(code);
                var hash = sha.ComputeHash(bytes);
                return Convert.ToBase64String(hash);
            }
        }

        public byte[] CompileToBytes(string code)
        {
            var script = CreateScript(code, "ScriptAssembly");
            var compilation = script.GetCompilation();

            // ⚠ The source text here HAS an encoding, and it arrives from
            //   `GetScriptOptions(...).WithFileEncoding(Encoding.UTF8)` — see the note there.
            //   Without it the emit below throws CS8055 for EVERY caller, BuildScript included,
            //   because a tree parsed from a bare string carries `Encoding == null` and Roslyn
            //   refuses to write a PDB for one. There used to be a re-parse of the tree here to
            //   paper over that; it is gone because the option fixes it at the source, and two
            //   mechanisms for one hazard is how a later reader ends up trusting the wrong one.

            using (var ms = new MemoryStream())
            {
                // ⚠⚠ EMBEDDED PDB (2026-12-05). The bytes produced here are what the SECOND run
                //   of a tool executes (`CodeRunner`'s assembly cache) and what a pack ships, and
                //   both reach the model through ScriptExecutor.ExecuteBinary — a raw `<Factory>`
                //   invoke. Without sequence points that path can name no line, so the same tool
                //   would report "at your line 143" on its first run and nothing at all on its
                //   second, which reads as the line having disappeared.
                //   ⚠ EMBEDDED, not a sidecar: the assembly is loaded from a byte[] with
                //   AssemblyLoadContext.LoadFromStream, where a .pdb file on disk is never found.
                //   An embedded portable PDB travels inside the PE, so the stack carries lines
                //   with no file to ship alongside it.
                var result = compilation.Emit(ms,
                    options: new EmitOptions(debugInformationFormat: DebugInformationFormat.Embedded));
                if (!result.Success)
                {
                    var errors = string.Join(Environment.NewLine, result.Diagnostics
                        .Where(d => d.Severity == DiagnosticSeverity.Error)
                        .Select(d => d.ToString()));
                    throw new Exception($"Compilation failed: {errors}");
                }
                return ms.ToArray();
            }
        }

        private ScriptOptions GetScriptOptions(string scriptName)
        {
            // Reference + import lists live in ScriptReferenceProvider — shared
            // with ReplSessionManager and SemanticTrackingGuard.
            var coreRefs = ScriptReferenceProvider.GetCoreReferences("ScriptCompiler");
            var revitRefs = ScriptReferenceProvider.GetRevitReferences("ScriptCompiler");

            return ScriptOptions.Default
                .WithReferences(coreRefs.Concat(revitRefs))
                .WithImports(ScriptReferenceProvider.GetImports(includeRevitSelection: false))
                .WithFilePath(scriptName)
                // ⚠⚠ THE ENCODING — and the reason it is not optional here (measured 2026-12-05).
                //   `CSharpScript.Create` takes a STRING, and the SourceText it builds from that
                //   string carries `Encoding == null` unless this option supplies one. Roslyn
                //   accepts that happily for an ordinary compile and then REFUSES it the moment
                //   a PDB is requested:
                //       TestScript(1,1): error CS8055: Cannot emit debug information for a
                //       source text without encoding.
                //   ⚠⚠ The trigger is WithFilePath, NOT debug info on its own. Probed in
                //   isolation: raw Roslyn + debug info PASSES, raw Roslyn + GetCompilation()
                //   first PASSES, raw Roslyn + WithFilePath + debug info FAILS. The REPL never
                //   hit it because it names its submission with a `#line 1 "script"` directive
                //   and sets no FilePath, while this class sets FilePath and had never asked for
                //   debug info — so the incompatibility sat latent until now.
                //   ⚠ WithFileEncoding is the cure, not a workaround: the tree keeps the name and
                //   the PDB can be emitted. Probed with both options set: PASS.
                .WithFileEncoding(Encoding.UTF8)
                // ⚠⚠ DEBUG INFO, for the same reason ReplSessionManager sets it (2026-12-05).
                //   Without it Roslyn scripting emits NO sequence points, so a gallery tool that
                //   throws at line 143 reported "Object reference not set to an instance of an
                //   object." and nothing else — while a compile error on the same line reported
                //   it precisely. The author (or the agent that wrote the tool) was then guessing.
                //   With it, the stack frame reads `in TestScript.cs:line 143`, because
                //   ScriptParser emits `#line 1 "<file>"` per file and the sequence point carries
                //   that mapped document and line. DiagnosticMapper.DescribeRuntimeLocation is the
                //   reader.
                //   ⚠ Cost is compile time, not run time: it is a DebugInformationFormat flag.
                .WithEmitDebugInformation(true);
        }


    }
}
