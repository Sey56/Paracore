using Microsoft.CodeAnalysis.CSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CoreScript.Engine.Core
{
    /// <summary>
    /// Graph export for the built-in gallery action. It emits a standalone .dyn containing only
    /// native Dynamo nodes: input nodes, one CodeBlock, Watch nodes and one Note annotation.
    /// </summary>
    public static partial class DynamoExportService
    {
        private static Result BuildGraph(Request request)
        {
            try
            {
                GraphScriptModel model = GraphScriptReader.Read((request.SourceScriptFile ?? "").Trim());

                string graphName = string.IsNullOrWhiteSpace(request.GraphName)
                    ? model.GraphName
                    : request.GraphName.Trim();
                string dynamoVersion = string.IsNullOrWhiteSpace(request.DynamoVersion)
                    ? "3.3"
                    : request.DynamoVersion.Trim();
                // The workspace format below stays 3.3; dynamoVersion is target metadata only.
                string outRoot = string.IsNullOrWhiteSpace(request.OutputFolder)
                    ? Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                        "Dynamo", "Dynamo Revit", "3.3", "graphs", "Paracore")
                    : Path.GetFullPath(request.OutputFolder.Trim());
                string graphPath = Path.Combine(outRoot, graphName + ".dyn");
                string manifestPath = Path.Combine(outRoot, graphName + ".manifest.json");
                if (request.WriteFiles && File.Exists(graphPath) && !request.OverwriteExisting)
                    throw new InvalidOperationException(
                        "Graph already exists: " + graphPath + ". Turn ON Overwrite Existing to replace it.");

                var report = new List<string>();
                var nodeJson = new JsonArray();
                var nodeViews = new JsonArray();
                var connectors = new JsonArray();
                var inputs = new JsonArray();
                var outputs = new JsonArray();
                var annotations = new JsonArray();

                Func<double, string> Num = v => v.ToString("R", CultureInfo.InvariantCulture);
                Func<string, string> Id = key =>
                {
                    byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes("paracore.graph.v1|" + key));
                    var b = new byte[16];
                    Array.Copy(digest, b, 16);
                    b[7] = (byte)((b[7] & 0x0f) | 0x40);
                    b[8] = (byte)((b[8] & 0x3f) | 0x80);
                    return new Guid(b).ToString("N");
                };
                Func<string, string> DashedId = key => Guid.ParseExact(Id(key), "N").ToString();
                Func<string, string, string> Pid = (nodeKey, suffix) => Id("port|" + nodeKey + "|" + suffix);
                Func<string, string, string, JsonObject> Port = (portId, name, description) => new JsonObject
                {
                    ["Id"] = portId,
                    ["Name"] = name,
                    ["Description"] = description,
                    ["UsingDefaultValue"] = false,
                    ["Level"] = 2,
                    ["UseLevels"] = false,
                    ["KeepListStructure"] = false
                };

                double xInput = 80, xStage1 = 420, xWatch = 1440;

                Action<string, string, double, double, double> addNumber =
                    (key, label, value, px, py) =>
                    {
                        string nodeId = Id("node|" + key);
                        string portId = Pid(key, "out");
                        nodeJson.Add(new JsonObject
                        {
                            ["ConcreteType"] = "CoreNodeModels.Input.DoubleSlider, CoreNodeModels",
                            ["NumberType"] = "Double",
                            ["MaximumValue"] = 1000000.0,
                            ["MinimumValue"] = 0.0,
                            ["StepValue"] = 1.0,
                            ["Id"] = nodeId,
                            ["NodeType"] = "NumberInputNode",
                            ["Inputs"] = new JsonArray(),
                            ["Outputs"] = new JsonArray(Port(portId, "", "Double")),
                            ["Replication"] = "Disabled",
                            ["Description"] = "Produces numeric values",
                            ["InputValue"] = value
                        });
                        nodeViews.Add(new JsonObject
                        {
                            ["Id"] = nodeId,
                            ["Name"] = label,
                            ["IsSetAsInput"] = true,
                            ["IsSetAsOutput"] = false,
                            ["Excluded"] = false,
                            ["ShowGeometry"] = true,
                            ["X"] = px,
                            ["Y"] = py
                        });
                        inputs.Add(new JsonObject
                        {
                            ["Id"] = nodeId,
                            ["Name"] = label,
                            ["Type"] = "number",
                            ["Type2"] = "number",
                            ["Value"] = Num(value),
                            ["MaximumValue"] = 1000000.0,
                            ["MinimumValue"] = 0.0,
                            ["StepValue"] = 1.0,
                            ["NumberType"] = "Double",
                            ["Description"] = label,
                            ["SelectedIndex"] = 0
                        });
                        report.Add("input  " + key + " = " + Num(value));
                    };

                Action<string, string, string, double, double> addString =
                    (key, label, value, px, py) =>
                    {
                        string nodeId = Id("node|" + key);
                        string portId = Pid(key, "out");
                        nodeJson.Add(new JsonObject
                        {
                            ["ConcreteType"] = "CoreNodeModels.Input.StringInput, CoreNodeModels",
                            ["InputValue"] = value,
                            ["Id"] = nodeId,
                            ["NodeType"] = "StringInputNode",
                            ["Inputs"] = new JsonArray(),
                            ["Outputs"] = new JsonArray(Port(portId, "", "String")),
                            ["Replication"] = "Disabled",
                            ["Description"] = label
                        });
                        nodeViews.Add(new JsonObject
                        {
                            ["Id"] = nodeId,
                            ["Name"] = label,
                            ["IsSetAsInput"] = true,
                            ["IsSetAsOutput"] = false,
                            ["Excluded"] = false,
                            ["ShowGeometry"] = true,
                            ["X"] = px,
                            ["Y"] = py
                        });
                        inputs.Add(new JsonObject
                        {
                            ["Id"] = nodeId,
                            ["Name"] = label,
                            ["Type"] = "string",
                            ["Type2"] = "string",
                            ["Value"] = value,
                            ["Description"] = label,
                            ["SelectedIndex"] = 0
                        });
                        report.Add("input  " + key + " = " + value);
                    };

                Action<string, string, bool, double, double> addBoolean =
                    (key, label, value, px, py) =>
                    {
                        string nodeId = Id("node|" + key);
                        string portId = Pid(key, "out");
                        nodeJson.Add(new JsonObject
                        {
                            ["ConcreteType"] = "CoreNodeModels.Input.BooleanInput, CoreNodeModels",
                            ["InputValue"] = value,
                            ["Id"] = nodeId,
                            ["NodeType"] = "BooleanInputNode",
                            ["Inputs"] = new JsonArray(),
                            ["Outputs"] = new JsonArray(Port(portId, "", "Boolean")),
                            ["Replication"] = "Disabled",
                            ["Description"] = label
                        });
                        nodeViews.Add(new JsonObject
                        {
                            ["Id"] = nodeId,
                            ["Name"] = label,
                            ["IsSetAsInput"] = true,
                            ["IsSetAsOutput"] = false,
                            ["Excluded"] = false,
                            ["ShowGeometry"] = true,
                            ["X"] = px,
                            ["Y"] = py
                        });
                        inputs.Add(new JsonObject
                        {
                            ["Id"] = nodeId,
                            ["Name"] = label,
                            ["Type"] = "boolean",
                            ["Type2"] = "boolean",
                            ["Value"] = value ? "true" : "false",
                            ["Description"] = label,
                            ["SelectedIndex"] = 0
                        });
                        report.Add("input  " + key + " = " + (value ? "true" : "false"));
                    };

                Action<string, string, string[], string, double, double> addStage =
                    (key, code, inNames, description, px, py) =>
                    {
                        string nodeId = Id("node|" + key);
                        var ins = new JsonArray();
                        foreach (string n in inNames) ins.Add(Port(Pid(key, "in|" + n), n, n));
                        var outs = new JsonArray();
                        string[] lines = code.Split('\n');
                        for (int i = 0; i < lines.Length; i++)
                            outs.Add(Port(Pid(key, "out|" + i), "", "Value of expression at line " + (i + 1)));
                        nodeJson.Add(new JsonObject
                        {
                            ["ConcreteType"] = "Dynamo.Graph.Nodes.CodeBlockNodeModel, DynamoCore",
                            ["Id"] = nodeId,
                            ["NodeType"] = "CodeBlockNode",
                            ["Inputs"] = ins,
                            ["Outputs"] = outs,
                            ["Replication"] = "Disabled",
                            ["Description"] = description,
                            ["Code"] = code
                        });
                        nodeViews.Add(new JsonObject
                        {
                            ["Id"] = nodeId,
                            ["Name"] = key,
                            ["IsSetAsInput"] = false,
                            ["IsSetAsOutput"] = false,
                            ["Excluded"] = false,
                            ["ShowGeometry"] = true,
                            ["X"] = px,
                            ["Y"] = py
                        });
                        report.Add("stage  " + key + " (" + inNames.Length + " in / " + lines.Length + " out)");
                    };

                Action<string, string, double, double> addWatch = (key, label, px, py) =>
                {
                    string nodeId = Id("node|" + key);
                    nodeJson.Add(new JsonObject
                    {
                        ["ConcreteType"] = "CoreNodeModels.Watch, CoreNodeModels",
                        ["WatchWidth"] = 220.0,
                        ["WatchHeight"] = 64.0,
                        ["Id"] = nodeId,
                        ["NodeType"] = "ExtensionNode",
                        ["Inputs"] = new JsonArray(Port(Pid(key, "in"), "", "Node to show output from")),
                        ["Outputs"] = new JsonArray(Port(Pid(key, "out"), "", "Node output")),
                        ["Replication"] = "Disabled",
                        ["Description"] = label
                    });
                    nodeViews.Add(new JsonObject
                    {
                        ["Id"] = nodeId,
                        ["Name"] = label,
                        ["IsSetAsInput"] = false,
                        ["IsSetAsOutput"] = true,
                        ["Excluded"] = false,
                        ["ShowGeometry"] = true,
                        ["X"] = px,
                        ["Y"] = py
                    });
                    outputs.Add(new JsonObject
                    {
                        ["Id"] = nodeId,
                        ["Name"] = label,
                        ["Type"] = "unknown",
                        ["InitialValue"] = "",
                        ["Description"] = label
                    });
                    report.Add("output " + key);
                };

                Action<string, string, string, string, string> wire = (wid, fromKey, fromPort, toKey, toPort) =>
                {
                    connectors.Add(new JsonObject
                    {
                        ["Start"] = Pid(fromKey, fromPort),
                        ["End"] = Pid(toKey, toPort),
                        ["Id"] = Id("wire|" + wid),
                        ["IsHidden"] = "False"
                    });
                };

                var paramByName = new Dictionary<string, GraphScriptModel.Param>(StringComparer.Ordinal);
                foreach (GraphScriptModel.Param pr in model.Params)
                    paramByName[pr.Name] = pr;

                double py = 80;
                Func<double> nextY = () => { double v = py; py += 150; return v; };

                var inputNodeKeys = new List<string>();
                foreach (GraphScriptModel.Param pr in model.Params)
                {
                    string key = "param_" + pr.Name;
                    inputNodeKeys.Add(key);

                    string label = string.IsNullOrWhiteSpace(pr.Summary) ? pr.Name : pr.Summary;
                    if (!string.IsNullOrWhiteSpace(pr.Unit)) label = label + " (" + pr.Unit + ")";

                    string t = pr.Type.ToLowerInvariant();
                    string def = pr.Default ?? "";

                    if (t == "int" || t == "long" || t == "short" || t == "byte" ||
                        t == "double" || t == "float" || t == "decimal")
                    {
                        double dv = 0;
                        if (!string.IsNullOrEmpty(def) &&
                            double.TryParse(def.TrimEnd('f', 'F', 'd', 'D', 'm', 'M'),
                                NumberStyles.Float, CultureInfo.InvariantCulture, out dv))
                        {
                            // keep parsed value
                        }
                        addNumber(key, label, dv, xInput, nextY());
                    }
                    else if (t == "bool")
                    {
                        addBoolean(key, label, def.Trim().Equals("true", StringComparison.OrdinalIgnoreCase), xInput, nextY());
                    }
                    else
                    {
                        addString(key, label, def.Trim().Trim('"'), xInput, nextY());
                    }
                }

                string[] codeLines = model.Code.Split('\n');
                var codeInputs = model.CodeInputs;
                var codeOutputs = model.CodeOutputs;

                if (codeInputs.Count == 0)
                    throw new InvalidOperationException(
                        "'" + model.ScriptName + "' cannot be exported as a Dynamo graph: its logic reads no " +
                        "values, so the graph would have nothing to supply.");

                addStage("body", model.Code, codeInputs.ToArray(),
                    "Runs " + model.ScriptName + (string.IsNullOrEmpty(model.MethodName)
                        ? "."
                        : "." + model.MethodName + "()."),
                    xStage1, 260);

                int wireIndex = 0;
                foreach (string codeIn in codeInputs)
                {
                    if (!paramByName.ContainsKey(codeIn))
                        throw new InvalidOperationException(
                            "Graph input '" + codeIn + "' has no matching Params property.");
                    string key = "param_" + codeIn;
                    wire("w" + (++wireIndex).ToString("D2"), key, "out", "body", "in|" + codeIn);
                }

                int watchY = 180;
                for (int i = 0; i < codeOutputs.Count; i++)
                {
                    string outName = codeOutputs[i];
                    addWatch("watch_" + outName, outName, xWatch, watchY);
                    wire("w" + (++wireIndex).ToString("D2"), "body", "out|" + i, "watch_" + outName, "in");
                    watchY += 160;
                }

                string helpText =
                    "Paracore graph: pure Dynamo logic only.\r\n" +
                    "Add native Revit nodes in Dynamo to read or write the model.\r\n" +
                    "Test on a copy first; check the Watch values before connecting writes.";
                annotations.Add(new JsonObject
                {
                    ["Id"] = Id("annotation|help"),
                    ["Title"] = helpText,
                    ["DescriptionText"] = (JsonNode?)null,
                    ["IsExpanded"] = true,
                    ["WidthAdjustment"] = 0.0,
                    ["HeightAdjustment"] = 0.0,
                    ["Nodes"] = new JsonArray(),
                    ["HasNestedGroups"] = false,
                    ["Left"] = xStage1,
                    ["Top"] = 30.0,
                    ["Width"] = 0.0,
                    ["Height"] = 0.0,
                    ["FontSize"] = 36.0,
                    ["GroupStyleId"] = "00000000-0000-0000-0000-000000000000",
                    ["InitialTop"] = 0.0,
                    ["InitialHeight"] = 0.0,
                    ["TextblockHeight"] = 0.0,
                    ["Background"] = "#FFC1D676"
                });

                var graph = new JsonObject
                {
                    ["Author"] = "Paracore",
                    ["Bindings"] = new JsonArray(),
                    ["Connectors"] = connectors,
                    ["Dependencies"] = new JsonArray(),
                    ["Description"] = "Paracore-authored " + graphName + " — generated from " +
                        Path.GetFileName(model.SourceFile) + ". Native nodes only; target Dynamo " +
                        dynamoVersion + "; workspace format 3.3.0.6316.",
                    ["ElementResolver"] = new JsonObject { ["ResolutionMap"] = new JsonObject() },
                    ["ExtensionWorkspaceData"] = new JsonArray(new JsonObject
                    {
                        ["ExtensionGuid"] = "28992e1d-abb9-417f-8b1b-05e053bee670",
                        ["Name"] = "Properties",
                        ["Version"] = "3.1",
                        ["Data"] = new JsonObject()
                    }),
                    ["GraphDocumentationURL"] = (JsonNode?)null,
                    ["Inputs"] = inputs,
                    ["IsCustomNode"] = false,
                    ["Linting"] = new JsonObject
                    {
                        ["activeLinter"] = "None",
                        ["activeLinterId"] = "7b75fb44-43fd-4631-a878-29f4d5d8399a",
                        ["warningCount"] = 0,
                        ["errorCount"] = 0
                    },
                    ["Name"] = graphName,
                    ["NodeLibraryDependencies"] = new JsonArray(),
                    ["Nodes"] = nodeJson,
                    ["Outputs"] = outputs,
                    ["Thumbnail"] = "",
                    ["Uuid"] = DashedId("graph|" + graphName),
                    ["View"] = new JsonObject
                    {
                        ["Annotations"] = annotations,
                        ["Camera"] = new JsonObject
                        {
                            ["Name"] = "_Background Preview",
                            ["EyeX"] = -11.702650547027588,
                            ["EyeY"] = 20.44056510925293,
                            ["EyeZ"] = -24.494302749633789,
                            ["LookX"] = 12.377099990844727,
                            ["LookY"] = -14.715733528137207,
                            ["LookZ"] = 6.1681365966796875,
                            ["UpX"] = 0.50565505027771,
                            ["UpY"] = 0.82511365413665771,
                            ["UpZ"] = 0.25199323892593384
                        },
                        ["ConnectorPins"] = new JsonArray(),
                        ["Dynamo"] = new JsonObject
                        {
                            ["ScaleFactor"] = 1.0,
                            ["HasRunWithoutCrash"] = false,
                            ["IsVisibleInDynamoLibrary"] = true,
                            ["Version"] = "3.3.0.6316",
                            ["RunType"] = "Manual",
                            ["RunPeriod"] = "1000"
                        },
                        ["NodeViews"] = nodeViews,
                        ["X"] = -481.57355697119573,
                        ["Y"] = -502.61166017684116,
                        ["Zoom"] = 0.79079942412653
                    }
                };

                var jsonOptions = new JsonSerializerOptions { WriteIndented = true };
                string graphJson = graph.ToJsonString(jsonOptions);
                ValidateGraphArtifact(graphJson, model, dynamoVersion, codeInputs, codeOutputs, Id);

                var utf8 = new UTF8Encoding(false);
                byte[] graphBytes = utf8.GetBytes(graphJson);
                string graphHash = Sha256Hex(graphBytes);

                var manifestObject = new JsonObject
                {
                    ["schema"] = "paracore.dynamo.graph/1.0",
                    ["graph"] = graphName + ".dyn",
                    ["graph_sha256"] = graphHash,
                    ["dynamo_version"] = dynamoVersion,
                    ["node_count"] = nodeJson.Count,
                    ["connector_count"] = connectors.Count,
                    ["source_script"] = Path.GetFileName(model.SourceFile),
                    ["exposed_inputs"] = new JsonArray(model.Params.Select(p => (JsonNode?)p.Name).ToArray()),
                    ["native_nodes_only"] = true,
                    ["note_annotation_count"] = annotations.Count,
                    ["generated_utc"] = DateTime.UtcNow.ToString("o")
                };
                string manifest = manifestObject.ToJsonString(jsonOptions);

                var contract = new JsonObject
                {
                    ["contract_version"] = "1.1",
                    ["tool_id"] = graphName,
                    ["export_mode"] = "Graph",
                    ["source_file"] = Path.GetFileName(model.SourceFile),
                    ["engine_identity_file"] = Path.GetFileName(EngineIdentityFile()),
                    ["engine_sha256"] = EngineIdentityHash(),
                    ["dynamo_target_version"] = dynamoVersion,
                    ["graph_sha256"] = graphHash,
                    ["node_count"] = nodeJson.Count,
                    ["connector_count"] = connectors.Count,
                    ["exposed_inputs"] = new JsonArray(model.Params.Select(p => (JsonNode?)p.Name).ToArray()),
                    ["native_nodes_only"] = true,
                    ["unit_convention"] = "source-declared millimetre inputs; no conversion in Dynamo code blocks",
                    ["port_order_policy"] = "code-block ports bind by first-read variable order; mismatch guard enforced"
                };
                string contractJson = contract.ToJsonString(jsonOptions);
                string contractHash = Sha256Hex(utf8.GetBytes(contractJson));

                JsonNode.Parse(manifest)?.AsObject();
                JsonNode.Parse(contractJson)?.AsObject();
                if (!manifest.Contains("\"graph_sha256\": \"" + graphHash + "\"", StringComparison.Ordinal))
                    throw new InvalidOperationException("Manifest graph hash does not match generated bytes.");

                var artifacts = new List<Artifact>
                {
                    new Artifact(graphName + ".dyn", graphBytes),
                    new Artifact(graphName + ".manifest.json", utf8.GetBytes(manifest)),
                    new Artifact("contract.json", utf8.GetBytes(contractJson))
                };

                report.Add("mode              Graph");
                report.Add("target            Dynamo " + dynamoVersion + " (workspace 3.3.0.6316)");
                report.Add("graph             " + graphPath);
                report.Add("manifest          " + manifestPath);
                report.Add("nodes             " + nodeJson.Count);
                report.Add("connectors        " + connectors.Count);
                report.Add("note annotations  " + annotations.Count);
                report.Add("graph bytes       " + graphBytes.Length);
                report.Add("graph sha256      " + graphHash);
                report.Add("contract sha256   " + contractHash);
                report.Add(request.WriteFiles
                    ? "DONE — open the .dyn in Dynamo " + dynamoVersion + "; all nodes are native and all wires are connected."
                    : "DRY RUN — nothing written. Turn ON Write Files to create the .dyn tool.");
                report.Add("NEXT — open the graph, check Watch values, then add native Revit nodes in Dynamo if you want model reads or writes.");

                return new Result(true, report, artifacts, graphJson, string.Empty, graphName,
                    contractJson, contractHash, outRoot, string.Empty);
            }
            catch (Exception ex)
            {
                return Failure(ex.Message);
            }
        }

        private static void ValidateGraphArtifact(
            string graphJson,
            GraphScriptModel model,
            string dynamoVersion,
            IReadOnlyList<string> codeInputs,
            IReadOnlyList<string> codeOutputs,
            Func<string, string> Id)
        {
            JsonObject root;
            try
            {
                root = JsonNode.Parse(graphJson)?.AsObject()
                    ?? throw new InvalidOperationException("Graph JSON root is null.");
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                throw new InvalidOperationException("Generated graph is not valid JSON: " + ex.Message);
            }

            var allowedTypes = new HashSet<string>(StringComparer.Ordinal)
            {
                "CoreNodeModels.Input.DoubleSlider, CoreNodeModels",
                "CoreNodeModels.Input.StringInput, CoreNodeModels",
                "CoreNodeModels.Input.BooleanInput, CoreNodeModels",
                "Dynamo.Graph.Nodes.CodeBlockNodeModel, DynamoCore",
                "CoreNodeModels.Watch, CoreNodeModels"
            };

            JsonArray nodes = root["Nodes"]?.AsArray()
                ?? throw new InvalidOperationException("Graph has no Nodes array.");
            JsonArray wires = root["Connectors"]?.AsArray()
                ?? throw new InvalidOperationException("Graph has no Connectors array.");
            JsonArray graphInputs = root["Inputs"]?.AsArray()
                ?? throw new InvalidOperationException("Graph has no Inputs array.");
            JsonArray graphOutputs = root["Outputs"]?.AsArray()
                ?? throw new InvalidOperationException("Graph has no Outputs array.");
            JsonObject view = root["View"]?.AsObject()
                ?? throw new InvalidOperationException("Graph has no View object.");
            JsonArray annotations = view["Annotations"]?.AsArray()
                ?? throw new InvalidOperationException("Graph View has no Annotations array.");

            var nodeIds = new HashSet<string>(StringComparer.Ordinal);
            var portIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonNode? nodeValue in nodes)
            {
                JsonObject node = nodeValue?.AsObject()
                    ?? throw new InvalidOperationException("Graph contains a null node.");
                string concrete = node["ConcreteType"]?.GetValue<string>() ?? "";
                if (!allowedTypes.Contains(concrete))
                    throw new InvalidOperationException("Graph contains unsupported node type: " + concrete);

                string nodeId = node["Id"]?.GetValue<string>() ?? "";
                if (string.IsNullOrEmpty(nodeId) || !nodeIds.Add(nodeId))
                    throw new InvalidOperationException("Graph node IDs are missing or duplicated.");

                foreach (JsonNode? portValue in node["Inputs"]?.AsArray() ?? new JsonArray())
                    CollectPortId(portValue, portIds);
                foreach (JsonNode? portValue in node["Outputs"]?.AsArray() ?? new JsonArray())
                    CollectPortId(portValue, portIds);
            }

            foreach (JsonNode? wireValue in wires)
            {
                JsonObject wire = wireValue?.AsObject()
                    ?? throw new InvalidOperationException("Graph contains a null connector.");
                string start = wire["Start"]?.GetValue<string>() ?? "";
                string end = wire["End"]?.GetValue<string>() ?? "";
                if (!portIds.Contains(start) || !portIds.Contains(end))
                    throw new InvalidOperationException("Graph connector references a missing port.");
            }

            if (graphJson.IndexOf("CoreNodeModels.Input.DoubleInput", StringComparison.Ordinal) >= 0)
                throw new InvalidOperationException("Graph contains a plain DoubleInput; exposed numeric inputs must be sliders.");
            if (view["X"] == null || view["Y"] == null || view["Zoom"] == null)
                throw new InvalidOperationException("Graph View block is missing X/Y/Zoom; Dynamo hangs on open without these.");
            JsonObject dynamo = view["Dynamo"]?.AsObject()
                ?? throw new InvalidOperationException("Graph View has no Dynamo metadata.");
            if (!dynamo.TryGetPropertyValue("Version", out JsonNode? versionNode) ||
                versionNode?.GetValue<string>() != "3.3.0.6316")
                throw new InvalidOperationException("Graph workspace version must remain 3.3.0.6316.");
            if (root["Description"]?.GetValue<string>()?.IndexOf(dynamoVersion, StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("Graph description does not record the target Dynamo version.");

            if (graphInputs.Count != model.Params.Count || graphInputs.Count != codeInputs.Count)
                throw new InvalidOperationException(
                    "Graph has " + graphInputs.Count + " exposed inputs but the script expects " +
                    model.Params.Count + ".");
            if (graphOutputs.Count != codeOutputs.Count)
                throw new InvalidOperationException(
                    "Graph has " + graphOutputs.Count + " Watch outputs but the script produces " +
                    codeOutputs.Count + ".");
            foreach (string codeIn in codeInputs)
            {
                if (!model.Params.Any(pp => pp.Name == codeIn))
                    throw new InvalidOperationException("Graph input '" + codeIn + "' has no Params property.");
                string expectedEnd = Id("port|body|in|" + codeIn);
                if (!wires.Any(w => w?["End"]?.GetValue<string>() == expectedEnd))
                    throw new InvalidOperationException("Graph input '" + codeIn + "' is not wired to the code block.");
            }

            if (wires.Count != codeInputs.Count + codeOutputs.Count)
                throw new InvalidOperationException("Graph connector count does not match inputs plus outputs.");
            for (int i = 0; i < codeOutputs.Count; i++)
            {
                string outName = codeOutputs[i];
                string expectedStart = Id("port|body|out|" + i.ToString(CultureInfo.InvariantCulture));
                string expectedEnd = Id("port|watch_" + outName + "|in");
                if (!wires.Any(w => w?["Start"]?.GetValue<string>() == expectedStart &&
                                    w?["End"]?.GetValue<string>() == expectedEnd))
                    throw new InvalidOperationException(
                        "Graph output '" + outName + "' is not wired from CodeBlock line " + (i + 1) + ".");
            }

            if (annotations.Count == 0)
                throw new InvalidOperationException("Graph has no in-graph help annotation.");
            string help = annotations[0]?["Title"]?.GetValue<string>() ?? "";
            if (help.IndexOf("native Revit nodes", StringComparison.OrdinalIgnoreCase) < 0 ||
                help.IndexOf("Test on a copy", StringComparison.OrdinalIgnoreCase) < 0)
                throw new InvalidOperationException("Graph help annotation is missing required guidance.");
        }

        private static void CollectPortId(JsonNode? portValue, HashSet<string> portIds)
        {
            JsonObject port = portValue?.AsObject()
                ?? throw new InvalidOperationException("Graph contains a null port.");
            string id = port["Id"]?.GetValue<string>() ?? "";
            if (string.IsNullOrEmpty(id) || !portIds.Add(id))
                throw new InvalidOperationException("Graph port IDs are missing or duplicated.");
        }

        private static Result Failure(string message) => new Result(false, Array.Empty<string>(),
            Array.Empty<Artifact>(), string.Empty, string.Empty, string.Empty, string.Empty,
            string.Empty, string.Empty, message);
    }
}
