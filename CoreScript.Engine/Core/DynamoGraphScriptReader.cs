using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CoreScript.Engine.Core
{
    /// <summary>
    /// Reads a Paracore gallery script and derives the DesignScript-safe body of a Dynamo Graph.
    ///
    /// A gallery script is graphable when it declares a public Params class and its logic is pure
    /// .NET that a Dynamo CodeBlock can execute. The decision is made from the Roslyn syntax tree:
    /// comments, string literals and member names cannot become phantom graph inputs.
    /// </summary>
    internal sealed class GraphScriptModel
    {
        public string ScriptName = "";
        public string SourceFile = "";
        public string GraphName = "";
        public string Summary = "";

        /// <summary>One Params property, in declaration order.</summary>
        public sealed class Param
        {
            public string Name = "";
            public string Type = "";
            public string Summary = "";
            public string Unit = "";
            public string Default = "";
        }

        public readonly List<Param> Params = new List<Param>();

        /// <summary>Non-null when the script's logic is a public static method we can call.</summary>
        public string MethodClass = "";
        public string MethodName = "";
        public string MethodReturnType = "";
        public string MethodBody = "";
        public readonly List<string> MethodParameters = new List<string>();

        /// <summary>The CodeBlock body the graph will run. Never contains host-only tokens.</summary>
        public string Code = "";

        /// <summary>Names the CodeBlock reads, in first-read order (Dynamo binds ports this way).</summary>
        public readonly List<string> CodeInputs = new List<string>();

        /// <summary>Names the CodeBlock produces, in output order.</summary>
        public readonly List<string> CodeOutputs = new List<string>();
    }

    internal static class GraphScriptReader
    {
        private static readonly HashSet<string> SupportedDeclarationTypes = new(StringComparer.Ordinal)
        {
            "var", "double", "int", "long", "short", "byte", "float", "decimal", "bool", "string", "object"
        };

        private static readonly HashSet<string> BuiltinIdentifiers = new(StringComparer.Ordinal)
        {
            "Math", "Ceiling", "Floor", "Abs", "Sqrt", "Min", "Max", "Pow", "Round", "Truncate",
            "PI", "E", "Double", "Int", "String", "Boolean"
        };

        private static readonly Dictionary<string, int> MathCallArity = new(StringComparer.Ordinal)
        {
            ["Ceiling"] = 1,
            ["Floor"] = 1,
            ["Abs"] = 1,
            ["Sqrt"] = 1,
            ["Min"] = 2,
            ["Max"] = 2,
            ["Pow"] = 2,
            ["Round"] = 1,
            ["Truncate"] = 1
        };

        private static readonly HashSet<string> HostOnlyIdentifiers = new(StringComparer.Ordinal)
        {
            "GetElements", "Doc", "FilteredElementCollector", "ScriptApi", "Println", "Show",
            "Transact", "Autodesk", "GetNum", "GetStr", "SetParam", "ElementId", "Wall", "Element"
        };

        private static readonly HashSet<string> EngineOnlyIdentifiers = new(StringComparer.Ordinal)
        {
            "GetNum", "GetStr", "SetParam"
        };

        public static GraphScriptModel Read(string sourceFile)
        {
            if (string.IsNullOrWhiteSpace(sourceFile))
                throw new InvalidOperationException(
                    "Graph export needs the selected tool's source file, but none was resolved. " +
                    "Reopen the gallery, pick a script, and try again.");

            if (!File.Exists(sourceFile))
                throw new InvalidOperationException("Graph export could not read the tool source: " + sourceFile);

            string source = File.ReadAllText(sourceFile);
            string scriptName = Path.GetFileNameWithoutExtension(sourceFile);

            var model = new GraphScriptModel
            {
                ScriptName = scriptName,
                SourceFile = sourceFile,
                GraphName = "Paracore_" + scriptName,
                Summary = scriptName
            };

            SyntaxTree tree = CSharpSyntaxTree.ParseText(source.Replace("\r\n", "\n"));

            ClassDeclarationSyntax? paramsClass = tree.GetRoot().DescendantNodes()
                .OfType<ClassDeclarationSyntax>()
                .FirstOrDefault(c => c.Identifier.Text == "Params" &&
                                     c.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword)));

            if (paramsClass == null)
                throw new InvalidOperationException(
                    "'" + scriptName + "' cannot be exported as a Dynamo graph because it has no " +
                    "'public class Params'. A graph needs a parameter contract so Dynamo can supply " +
                    "the inputs. Add a 'public class Params' with public auto-properties " +
                    "('public int MaxLengthMm { get; set; } = 2000;') and export again.");

            ReadParams(paramsClass, model);

            if (model.Params.Count == 0)
                throw new InvalidOperationException(
                    "'" + scriptName + "' declares 'public class Params' but it has no public " +
                    "auto-properties, so there is nothing for Dynamo to supply. Use lines like " +
                    "'public int MaxLengthMm { get; set; } = 2000;' and export again.");

            MethodDeclarationSyntax? method = tree.GetRoot().DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .FirstOrDefault(m => m.Modifiers.Any(x => x.IsKind(SyntaxKind.PublicKeyword)) &&
                                     m.Modifiers.Any(x => x.IsKind(SyntaxKind.StaticKeyword)) &&
                                     m.Body != null);

            var bindings = new Dictionary<string, string>(StringComparer.Ordinal);
            List<StatementSyntax> statements;
            bool isMethod;

            if (method != null)
            {
                isMethod = true;
                model.MethodClass = method.Parent is ClassDeclarationSyntax cls ? cls.Identifier.Text : "";
                model.MethodName = method.Identifier.Text;
                model.MethodReturnType = method.ReturnType.ToString();
                model.MethodBody = method.Body!.ToString();

                foreach (ParameterSyntax p in method.ParameterList.Parameters)
                    model.MethodParameters.Add(p.Identifier.Text);

                if (model.MethodParameters.Count != model.Params.Count)
                    throw new InvalidOperationException(
                        "'" + scriptName + "' cannot be exported as a Dynamo graph: method '" +
                        method.Identifier.Text + "' takes " + model.MethodParameters.Count +
                        " argument(s) but Params declares " + model.Params.Count +
                        ". Give the method one parameter per Params property, in the same order.");

                for (int i = 0; i < model.MethodParameters.Count; i++)
                    bindings[model.MethodParameters[i]] = model.Params[i].Name;

                statements = method.Body!.Statements.ToList();
            }
            else
            {
                isMethod = false;
                statements = tree.GetRoot().DescendantNodes()
                    .OfType<GlobalStatementSyntax>()
                    .Select(g => g.Statement)
                    .ToList();

                if (statements.Count == 0)
                    throw new InvalidOperationException(
                        "'" + scriptName + "' cannot be exported as a Dynamo graph: it has no public " +
                        "static method and no top-level statements for a Dynamo CodeBlock to run. " +
                        "Give it a 'public static' method, or move the logic into top-level statements, " +
                        "and export again.");
            }

            CheckHostOnlyTokens(scriptName, statements);

            var emitter = new GraphBodyEmitter(model, bindings, isMethod);
            emitter.Emit(statements);

            model.Code = emitter.Code;
            model.CodeInputs.AddRange(emitter.Inputs);
            model.CodeOutputs.AddRange(emitter.Outputs);
            return model;
        }

        /// <summary>Reads the public auto-properties of the Params class.</summary>
        private static void ReadParams(ClassDeclarationSyntax paramsClass, GraphScriptModel model)
        {
            string pendingSummary = "";
            string pendingUnit = "";

            foreach (MemberDeclarationSyntax member in paramsClass.Members)
            {
                string trivia = member.GetLeadingTrivia()
                    .Select(t => t.ToString())
                    .Aggregate("", (a, b) => a + b);

                string summary = Parsers.XmlDocParser.ExtractDescription(member.GetLeadingTrivia());

                string unit = "";
                int u = trivia.IndexOf("[Unit(\"", StringComparison.Ordinal);
                if (u >= 0)
                {
                    int q1 = trivia.IndexOf('"', u) + 1;
                    int q2 = trivia.IndexOf('"', q1);
                    if (q2 > q1) unit = trivia.Substring(q1, q2 - q1);
                }

                if (member is PropertyDeclarationSyntax prop &&
                    prop.Modifiers.Any(m => m.IsKind(SyntaxKind.PublicKeyword)) &&
                    prop.AccessorList != null &&
                    prop.AccessorList.Accessors.Any(a => a.IsKind(SyntaxKind.GetAccessorDeclaration)) &&
                    prop.AccessorList.Accessors.Any(a => a.IsKind(SyntaxKind.SetAccessorDeclaration)))
                {
                    string type = prop.Type.ToString();
                    string name = prop.Identifier.Text;

                    string attributeUnit = "";
                    foreach (AttributeListSyntax list in prop.AttributeLists)
                    {
                        foreach (AttributeSyntax attr in list.Attributes)
                        {
                            if (!attr.Name.ToString().EndsWith("Unit", StringComparison.Ordinal) ||
                                attr.ArgumentList == null) continue;
                            foreach (AttributeArgumentSyntax arg in attr.ArgumentList.Arguments)
                            {
                                string text = arg.ToString().Trim();
                                if (text.Length >= 2 && text.StartsWith("\"", StringComparison.Ordinal) &&
                                    text.EndsWith("\"", StringComparison.Ordinal))
                                    attributeUnit = text.Substring(1, text.Length - 2);
                            }
                        }
                    }

                    string effectiveUnit = !string.IsNullOrWhiteSpace(attributeUnit)
                        ? attributeUnit
                        : (!string.IsNullOrWhiteSpace(unit) ? unit : pendingUnit);

                    model.Params.Add(new GraphScriptModel.Param
                    {
                        Name = name,
                        Type = type,
                        Summary = string.IsNullOrWhiteSpace(summary) ? pendingSummary : summary,
                        Unit = effectiveUnit,
                        Default = prop.Initializer?.Value.ToString().Trim() ?? ""
                    });

                    pendingSummary = "";
                    pendingUnit = "";
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(summary)) pendingSummary = summary;
                if (!string.IsNullOrWhiteSpace(unit)) pendingUnit = unit;
            }
        }

        private static void CheckHostOnlyTokens(string scriptName, IEnumerable<StatementSyntax> statements)
        {
            foreach (IdentifierNameSyntax id in statements.SelectMany(s => s.DescendantNodesAndSelf())
                .OfType<IdentifierNameSyntax>())
            {
                string name = id.Identifier.Text;
                if (!HostOnlyIdentifiers.Contains(name)) continue;

                string owner = EngineOnlyIdentifiers.Contains(name) ? "Paracore engine helper" : "host-only token";
                throw new InvalidOperationException(
                    "'" + scriptName + "' line " + Line(id) + ": cannot export as a Dynamo graph because it uses the " +
                    owner + " '" + name + "'. A Graph CodeBlock is pure Dynamo and cannot call Revit or " +
                    "the Paracore engine. Use a native Dynamo node in Dynamo, or keep this script as a gallery tool.");
            }
        }

        private static int Line(SyntaxNode node) =>
            node.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

        /// <summary>
        /// Converts a validated statement list into DesignScript statements while deriving the
        /// first-read inputs and ordered outputs. No token scanning is used anywhere in this class.
        /// </summary>
        private sealed class GraphBodyEmitter
        {
            private readonly GraphScriptModel _model;
            private readonly Dictionary<string, string> _bindings;
            private readonly bool _isMethod;
            private readonly HashSet<string> _paramNames;
            private readonly HashSet<string> _assigned = new(StringComparer.Ordinal);
            private readonly HashSet<string> _inputSet = new(StringComparer.Ordinal);
            private readonly List<string> _inputs = new List<string>();
            private readonly List<string> _outputs = new List<string>();
            private readonly List<string> _lines = new List<string>();
            private int _returnCount;

            public GraphBodyEmitter(GraphScriptModel model, Dictionary<string, string> bindings, bool isMethod)
            {
                _model = model;
                _bindings = bindings;
                _isMethod = isMethod;
                _paramNames = new HashSet<string>(model.Params.Select(p => p.Name), StringComparer.Ordinal);
            }

            public IReadOnlyList<string> Inputs => _inputs;
            public IReadOnlyList<string> Outputs => _outputs;
            public string Code => string.Join("\n", _lines);

            public void Emit(IEnumerable<StatementSyntax> statements)
            {
                foreach (StatementSyntax statement in statements)
                {
                    switch (statement)
                    {
                        case LocalDeclarationStatementSyntax local when IsParamsInstantiation(local):
                            continue;

                        case LocalDeclarationStatementSyntax local:
                            EmitLocal(local);
                            break;

                        case ExpressionStatementSyntax expression when
                            expression.Expression is AssignmentExpressionSyntax assignment &&
                            assignment.IsKind(SyntaxKind.SimpleAssignmentExpression):
                            EmitAssignment(assignment);
                            break;

                        case ReturnStatementSyntax ret when _isMethod:
                            EmitReturn(ret);
                            break;

                        case IfStatementSyntax:
                            Fail(statement, "C# 'if' cannot run in a Dynamo CodeBlock. " +
                                "Use an inline conditional: condition ? a : b.");
                            break;

                        case ForStatementSyntax:
                        case ForEachStatementSyntax:
                        case WhileStatementSyntax:
                        case DoStatementSyntax:
                            Fail(statement, "Loops cannot run in a Dynamo CodeBlock. " +
                                "Keep the logic as assignments and do iteration with Dynamo nodes.");
                            break;

                        case SwitchStatementSyntax:
                            Fail(statement, "'switch' cannot run in a Dynamo CodeBlock. " +
                                "Use an inline conditional with Params inputs.");
                            break;

                        case TryStatementSyntax:
                        case UsingStatementSyntax:
                        case LockStatementSyntax:
                        case FixedStatementSyntax:
                        case UnsafeStatementSyntax:
                            Fail(statement, "This C# statement cannot run in a Dynamo CodeBlock. " +
                                "Use plain assignments with scalar values.");
                            break;

                        case ReturnStatementSyntax:
                            Fail(statement, "'return' is only valid inside an exported public static method.");
                            break;

                        default:
                            Fail(statement, "only initialized declarations and simple assignments are " +
                                "supported in a Dynamo Graph. Use 'name = expression;' with scalar values.");
                            break;
                    }
                }

                if (_isMethod && _returnCount == 0)
                    throw new InvalidOperationException(
                        "'" + _model.ScriptName + "' cannot be exported as a Dynamo graph: method '" +
                        _model.MethodName + "' does not return a value. Add one 'return <expression>;' " +
                        "so the graph has an output to Watch.");

                foreach (GraphScriptModel.Param p in _model.Params)
                {
                    if (_inputSet.Contains(p.Name)) continue;
                    throw new InvalidOperationException(
                        "'" + _model.ScriptName + "' cannot be exported as a Dynamo graph: Param '" +
                        p.Name + "' is declared but never read. Remove it from Params or use it in the logic.");
                }

                if (_inputs.Count == 0)
                    throw new InvalidOperationException(
                        "'" + _model.ScriptName + "' cannot be exported as a Dynamo graph: its logic reads no " +
                        "Params values, so the graph would have nothing to supply.");
            }

            private void EmitLocal(LocalDeclarationStatementSyntax local)
            {
                if (local.Declaration.Variables.Count != 1)
                    Fail(local, "declare one variable per statement in a Dynamo Graph.");

                VariableDeclaratorSyntax variable = local.Declaration.Variables[0];
                if (variable.Initializer == null)
                    Fail(local, "'" + variable.Identifier.Text + "' is a bare declaration. " +
                        "Give it a value in the declaration, for example 'double x = 0;'.");

                string type = local.Declaration.Type.ToString();
                if (!SupportedDeclarationTypes.Contains(type))
                    Fail(local, "declaration type '" + type + "' cannot run in a Dynamo CodeBlock. " +
                        "Use double, int, bool, string, object or var.");

                string name = variable.Identifier.Text;
                RejectInputAssignment(local, name);

                ExpressionSyntax value = variable.Initializer!.Value;
                ValidateExpression(value);
                CollectIdentifiers(value);
                MarkAssigned(name);

                _lines.Add(name + " = " + Render(value) + ";");
            }

            private void EmitAssignment(AssignmentExpressionSyntax assignment)
            {
                if (assignment.Left is not IdentifierNameSyntax left)
                {
                    Fail(assignment, "the left side of an assignment must be a simple variable name.");
                    return;
                }

                string name = left.Identifier.Text;
                RejectInputAssignment(assignment, name);

                ExpressionSyntax value = assignment.Right;
                ValidateExpression(value);
                CollectIdentifiers(value);
                MarkAssigned(name);

                _lines.Add(name + " = " + Render(value) + ";");
            }

            private void EmitReturn(ReturnStatementSyntax ret)
            {
                if (ret.Expression == null)
                    Fail(ret, "a bare 'return' has no value for the graph to Watch.");
                if (++_returnCount > 1)
                    Fail(ret, "use a single 'return <expression>;' so the graph has one deterministic result.");

                ExpressionSyntax value = ret.Expression!;
                ValidateExpression(value);
                CollectIdentifiers(value);
                MarkAssigned("result");

                _lines.Add("result = " + Render(value) + ";");
            }

            private void RejectInputAssignment(SyntaxNode node, string name)
            {
                if (_paramNames.Contains(name))
                    Fail(node, "'" + name + "' is a Params input and cannot be assigned. " +
                        "Assign the value to a new local name.");
            }

            private void MarkAssigned(string name)
            {
                _assigned.Add(name);
                if (!_outputs.Contains(name)) _outputs.Add(name);
            }

            private string MapIdentifier(string name) =>
                _bindings.TryGetValue(name, out string? mapped) ? mapped : name;

            private void ValidateExpression(ExpressionSyntax expression)
            {
                switch (expression)
                {
                    case LiteralExpressionSyntax:
                        return;

                    case IdentifierNameSyntax id:
                        ValidateIdentifier(id);
                        return;

                    case ParenthesizedExpressionSyntax parenthesized:
                        ValidateExpression(parenthesized.Expression);
                        return;

                    case ConditionalExpressionSyntax conditional:
                        ValidateExpression(conditional.Condition);
                        ValidateExpression(conditional.WhenTrue);
                        ValidateExpression(conditional.WhenFalse);
                        return;

                    case BinaryExpressionSyntax binary:
                        if (!IsAllowedBinary(binary.Kind()))
                            Fail(binary, "operator '" + binary.OperatorToken.Text + "' cannot run in a Dynamo CodeBlock.");
                        ValidateExpression(binary.Left);
                        ValidateExpression(binary.Right);
                        return;

                    case PrefixUnaryExpressionSyntax unary:
                        if (!unary.IsKind(SyntaxKind.UnaryMinusExpression) &&
                            !unary.IsKind(SyntaxKind.UnaryPlusExpression) &&
                            !unary.IsKind(SyntaxKind.LogicalNotExpression))
                            Fail(unary, "operator '" + unary.OperatorToken.Text + "' cannot run in a Dynamo CodeBlock.");
                        ValidateExpression(unary.Operand);
                        return;

                    case MemberAccessExpressionSyntax member:
                        ValidateMemberAccess(member);
                        return;

                    case InvocationExpressionSyntax invocation:
                        ValidateInvocation(invocation);
                        return;

                    case CastExpressionSyntax:
                        Fail(expression, "C# casts cannot run in a Dynamo CodeBlock. " +
                            "Use Math.Floor, Math.Ceiling or Math.Round, or keep the value as double.");
                        return;

                    case InterpolatedStringExpressionSyntax:
                        Fail(expression, "string interpolation cannot run in a Dynamo CodeBlock. " +
                            "Put the pieces in string Params inputs and join them with '+'.");
                        return;

                    case ObjectCreationExpressionSyntax:
                    case ImplicitObjectCreationExpressionSyntax:
                        Fail(expression, "object creation cannot run in a Dynamo CodeBlock. " +
                            "Use scalar values supplied by Params inputs.");
                        return;

                    case ElementAccessExpressionSyntax:
                        Fail(expression, "indexed access cannot run in a Dynamo CodeBlock. " +
                            "Supply individual scalar values through Params inputs.");
                        return;

                    case LambdaExpressionSyntax:
                    case AnonymousMethodExpressionSyntax:
                        Fail(expression, "lambdas and anonymous methods cannot run in a Dynamo CodeBlock.");
                        return;

                    default:
                        Fail(expression, "expression '" + expression.ToString() + "' is not supported in a Dynamo CodeBlock. " +
                            "Use assignments with literals, Params values, '?:', comparisons and Math.* calls.");
                        return;
                }
            }

            private void ValidateIdentifier(IdentifierNameSyntax id)
            {
                string name = id.Identifier.Text;
                if (BuiltinIdentifiers.Contains(name)) return;

                string mapped = MapIdentifier(name);
                if (_paramNames.Contains(mapped) || _assigned.Contains(mapped)) return;

                Fail(id, "'" + name + "' is not declared. Add it to Params or assign it before use.");
            }

            private void ValidateMemberAccess(MemberAccessExpressionSyntax member)
            {
                if (TryParamMember(member, out _)) return;
                if (IsMathMember(member)) return;

                Fail(member, "member access '" + member + "' cannot run in a Dynamo CodeBlock. " +
                    "Use a Params value or a Math.* function.");
            }

            private void ValidateInvocation(InvocationExpressionSyntax invocation)
            {
                if (invocation.Expression is MemberAccessExpressionSyntax member && IsMathCall(member))
                {
                    string methodName = member.Name.Identifier.Text;
                    int expected = MathCallArity[methodName];
                    if (invocation.ArgumentList.Arguments.Count != expected)
                        Fail(invocation, "Math." + methodName + " expects " + expected + " argument(s).");
                    foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
                        ValidateExpression(argument.Expression);
                    return;
                }

                Fail(invocation, "call '" + invocation + "' cannot run in a Dynamo CodeBlock. " +
                    "Only whitelisted Math.* functions are supported.");
            }

            private void CollectIdentifiers(ExpressionSyntax expression)
            {
                switch (expression)
                {
                    case LiteralExpressionSyntax:
                        return;

                    case IdentifierNameSyntax id:
                        CollectIdentifier(id.Identifier.Text);
                        return;

                    case ParenthesizedExpressionSyntax parenthesized:
                        CollectIdentifiers(parenthesized.Expression);
                        return;

                    case ConditionalExpressionSyntax conditional:
                        CollectIdentifiers(conditional.Condition);
                        CollectIdentifiers(conditional.WhenTrue);
                        CollectIdentifiers(conditional.WhenFalse);
                        return;

                    case BinaryExpressionSyntax binary:
                        CollectIdentifiers(binary.Left);
                        CollectIdentifiers(binary.Right);
                        return;

                    case PrefixUnaryExpressionSyntax unary:
                        CollectIdentifiers(unary.Operand);
                        return;

                    case MemberAccessExpressionSyntax member:
                        if (TryParamMember(member, out string? name)) AddInput(name!);
                        return;

                    case InvocationExpressionSyntax invocation:
                        foreach (ArgumentSyntax argument in invocation.ArgumentList.Arguments)
                            CollectIdentifiers(argument.Expression);
                        return;
                }
            }

            private void CollectIdentifier(string rawName)
            {
                if (BuiltinIdentifiers.Contains(rawName)) return;

                string name = MapIdentifier(rawName);
                if (!_paramNames.Contains(name) || _assigned.Contains(name)) return;
                AddInput(name);
            }

            private void AddInput(string name)
            {
                if (_inputSet.Add(name)) _inputs.Add(name);
            }

            private bool TryParamMember(MemberAccessExpressionSyntax member, out string? name)
            {
                name = null;
                if (member.Expression is not IdentifierNameSyntax owner) return false;
                if (!owner.Identifier.Text.Equals("p", StringComparison.Ordinal) &&
                    !owner.Identifier.Text.Equals("params", StringComparison.Ordinal)) return false;

                string memberName = member.Name.Identifier.Text;
                if (!_paramNames.Contains(memberName)) return false;

                name = memberName;
                return true;
            }

            private static bool IsMathMember(MemberAccessExpressionSyntax member) =>
                member.Expression is IdentifierNameSyntax owner &&
                owner.Identifier.Text.Equals("Math", StringComparison.Ordinal) &&
                (MathCallArity.ContainsKey(member.Name.Identifier.Text) ||
                 member.Name.Identifier.Text.Equals("PI", StringComparison.Ordinal) ||
                 member.Name.Identifier.Text.Equals("E", StringComparison.Ordinal));

            private static bool IsMathCall(MemberAccessExpressionSyntax member) =>
                member.Expression is IdentifierNameSyntax owner &&
                owner.Identifier.Text.Equals("Math", StringComparison.Ordinal) &&
                MathCallArity.ContainsKey(member.Name.Identifier.Text);

            private static bool IsAllowedBinary(SyntaxKind kind) =>
                kind == SyntaxKind.AddExpression ||
                kind == SyntaxKind.SubtractExpression ||
                kind == SyntaxKind.MultiplyExpression ||
                kind == SyntaxKind.DivideExpression ||
                kind == SyntaxKind.ModuloExpression ||
                kind == SyntaxKind.LessThanExpression ||
                kind == SyntaxKind.GreaterThanExpression ||
                kind == SyntaxKind.LessThanOrEqualExpression ||
                kind == SyntaxKind.GreaterThanOrEqualExpression ||
                kind == SyntaxKind.EqualsExpression ||
                kind == SyntaxKind.NotEqualsExpression ||
                kind == SyntaxKind.LogicalAndExpression ||
                kind == SyntaxKind.LogicalOrExpression;

            private static bool IsParamsInstantiation(LocalDeclarationStatementSyntax local)
            {
                if (local.Declaration.Variables.Count != 1) return false;
                VariableDeclaratorSyntax variable = local.Declaration.Variables[0];
                if (variable.Initializer == null) return false;

                string type = local.Declaration.Type.ToString();
                if (type.Equals("Params", StringComparison.Ordinal) &&
                    variable.Initializer.Value is ImplicitObjectCreationExpressionSyntax)
                    return true;

                return type.Equals("var", StringComparison.Ordinal) &&
                       variable.Initializer.Value is ObjectCreationExpressionSyntax created &&
                       created.Type.ToString().Equals("Params", StringComparison.Ordinal);
            }

            private string Render(ExpressionSyntax expression)
            {
                var rewriter = new GraphSyntaxRewriter(_bindings);
                return rewriter.Visit(expression)!.ToString();
            }

            private void Fail(SyntaxNode node, string message) =>
                throw new InvalidOperationException(
                    "'" + _model.ScriptName + "' line " + Line(node) + ": " + message);
        }

        /// <summary>
        /// Rewrites only the syntax that DesignScript cannot spell: p.Param -> Param and
        /// method-parameter names -> Params names. Literals are never touched.
        /// </summary>
        private sealed class GraphSyntaxRewriter : CSharpSyntaxRewriter
        {
            private readonly Dictionary<string, string> _bindings;

            public GraphSyntaxRewriter(Dictionary<string, string> bindings)
            {
                _bindings = bindings;
            }

            public override SyntaxNode? VisitIdentifierName(IdentifierNameSyntax node)
            {
                if (_bindings.TryGetValue(node.Identifier.Text, out string? mapped))
                {
                    return node.WithIdentifier(SyntaxFactory.Identifier(
                        node.Identifier.LeadingTrivia, mapped, node.Identifier.TrailingTrivia));
                }
                return base.VisitIdentifierName(node);
            }

            public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
            {
                if (node.Expression is IdentifierNameSyntax owner &&
                    (owner.Identifier.Text.Equals("p", StringComparison.Ordinal) ||
                     owner.Identifier.Text.Equals("params", StringComparison.Ordinal)))
                {
                    return SyntaxFactory.IdentifierName(node.Name.Identifier.Text)
                        .WithTriviaFrom(node);
                }
                return base.VisitMemberAccessExpression(node);
            }
        }
    }
}
