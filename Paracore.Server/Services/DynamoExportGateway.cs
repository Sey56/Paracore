using CoreScript;
using Grpc.Core;
using System;
using System.IO;
using System.Threading.Tasks;

namespace Paracore.Server.Services
{
    /// <summary>
    /// Dynamo export answered by the DESKTOP sidecar, with Revit closed.
    ///
    /// <para>
    /// Export compiles pure .NET and builds a graph JSON. It reads a <c>.cs</c> file and
    /// writes a user-data folder; it never opens a Revit document, never needs
    /// <c>UIApplication</c>, and never inspects the model. Running it through the
    /// add-in was therefore an accident of how it was first written, not a
    /// requirement — and it made the whole feature unusable while Revit was closed.
    /// </para>
    ///
    /// <para>
    /// ⚠ THE VERSION IS THE USER'S CHOICE, NOT REVIT'S. With Revit closed there is no
    /// connected Revit year to read, so the modal's dropdown is the only honest
    /// source: it decides both the target Dynamo engine and the
    /// <c>%APPDATA%\Dynamo\Dynamo Revit\&lt;folder&gt;</c> write path, which exists on
    /// disk for every version regardless of whether that Revit is running.
    /// </para>
    ///
    /// <para>
    /// ⚠ THE GALLERY-SCRIPT DECISIONS ARE MADE HERE. Whether a script is exportable —
    /// for Graph, a <c>Params</c> class whose inputs are all read and whose logic is
    /// scalar DesignScript; for Methods, a public static class with scalar methods and
    /// XML docs — is decided by the engine's own reader/parser, in this process. That
    /// is the same code the add-in path used, so a preview here is not an
    /// approximation of the Revit answer: it IS the answer.
    /// </para>
    /// </summary>
    public sealed class DynamoExportGateway
    {
        private readonly string _logPath;

        public DynamoExportGateway(string logPath)
        {
            _logPath = logPath;
        }

        public Task<BuildDynamoExportResponse> BuildAsync(
            BuildDynamoExportRequest request, ServerCallContext context)
        {
            try
            {
                string kind = (request.ExportKind ?? "Methods").Trim();

                // ⚠ The engine validates the kind too, but a bad kind must not reach a
                //   path-building branch first: the default output folder depends on it.
                if (!kind.Equals("Methods", StringComparison.OrdinalIgnoreCase) &&
                    !kind.Equals("Graph", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(Fail(
                        "Unsupported export kind '" + kind + "'. Supported: Methods, Graph"));
                }

                string scriptFile = (request.ScriptFile ?? "").Trim();
                if (scriptFile.Length == 0)
                    return Task.FromResult(Fail("No script file was provided for export."));
                if (!File.Exists(scriptFile))
                    return Task.FromResult(Fail("Script file not found: " + scriptFile));

                string outputFolder = (request.OutputFolder ?? "").Trim();
                if (outputFolder.Length == 0)
                    outputFolder = DefaultOutputFolder(kind, request.DynamoVersion);

                var result = CoreScript.Engine.Core.DynamoExportService.Build(
                    new CoreScript.Engine.Core.DynamoExportService.Request(
                        Mode: kind,
                        SourceParamsFile: (request.ParamsFile ?? "").Trim(),
                        SourceScriptFile: scriptFile,
                        ClassPrefix: request.ClassPrefix ?? "",
                        NodeClassName: request.NodeClassName ?? "",
                        AssemblyName: request.AssemblyName ?? "",
                        PackageName: request.PackageName ?? "",
                        OutputFolder: outputFolder,
                        DynamoVersion: (request.DynamoVersion ?? "").Trim(),
                        WriteFiles: request.WriteFiles,
                        OverwriteExisting: request.OverwriteExisting,
                        GraphName: request.GraphName ?? ""));

                WriteLog(kind + (request.WriteFiles ? " write" : " preview") + " -> " +
                         (result.Success ? "ok" : "failed: " + result.ErrorMessage));

                return Task.FromResult(new BuildDynamoExportResponse
                {
                    Success = result.Success,
                    ErrorMessage = result.ErrorMessage ?? "",
                    ResultJson = result.ToJson(),
                });
            }
            catch (Exception ex)
            {
                WriteLog("export threw: " + ex.Message);
                return Task.FromResult(Fail(ex.Message));
            }
        }

        /// <summary>
        /// <c>%APPDATA%\Dynamo\Dynamo Revit\&lt;data folder&gt;</c> for the selected version.
        /// Methods land at the package ROOT because that is what Dynamo scans for
        /// packages; Graph lands in the conventional <c>graphs\Paracore</c> subfolder.
        /// ⚠ These folders are created by Dynamo itself and by earlier exports, so they
        /// exist with Revit closed. A folder that does not exist yet is not an error:
        /// the write path creates it, and Dynamo will still scan it once Revit opens.
        /// </summary>
        internal static string DefaultOutputFolder(string kind, string dynamoVersion)
        {
            string version = (dynamoVersion ?? "").Trim();
            // 4.0 belongs to the "27.0" data folder; 3.4 to "3.4"; 3.3 to "3.3".
            string dataFolder =
                version.StartsWith("4.", StringComparison.Ordinal) ? "27.0" :
                version.StartsWith("3.4", StringComparison.Ordinal) ? "3.4" :
                "3.3";

            string root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Dynamo", "Dynamo Revit", dataFolder);

            return kind.Equals("Graph", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(root, "graphs", "Paracore")
                : root;
        }

        private static BuildDynamoExportResponse Fail(string message) =>
            new BuildDynamoExportResponse { Success = false, ErrorMessage = message ?? "", ResultJson = "" };

        private void WriteLog(string message)
        {
            try
            {
                File.AppendAllText(_logPath,
                    "[" + DateTime.Now.ToString("HH:mm:ss") + "] [DynamoExport] " + message + Environment.NewLine);
            }
            catch { /* logging must never fail an export */ }
        }
    }
}
