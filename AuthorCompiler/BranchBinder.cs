using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CSConfig.AuthorCompiler;

internal sealed class BranchBinder(CSharpCompilation compilation, SyntaxTree tree)
{
    internal static InvalidDataException Error(Location location, string message)
    {
        var line = location.GetMappedLineSpan();
        return new($"{line.Path}({line.StartLinePosition.Line + 1},{line.StartLinePosition.Character + 1}): error CSCFG001: {message}");
    }

    readonly SemanticModel model = compilation.GetSemanticModel(tree);
    readonly HashSet<IMethodSymbol> visiting = new(SymbolEqualityComparer.Default);

    // A menu starts a new lexical body in its callback. Only its outer call belongs to this scope.
    static IEnumerable<SyntaxNode> BodyNodes(SyntaxNode node) =>
        node.DescendantNodesAndSelf(n => n is not AnonymousFunctionExpressionSyntax and not LocalFunctionStatementSyntax);

    static bool Api(ITypeSymbol? type, params string[] names) =>
        type?.ContainingNamespace?.ToDisplayString() == "CSConfig.Runtime" && names.Contains(type.Name);

    static bool IsMenu(ITypeSymbol? type) => Api(type, "IMenu", "MenuScope", "Choice") || ObjectMenu(type);
    static bool ObjectMenu(ITypeSymbol? type)
    {
        for (var current = type; current != null; current = current.BaseType)
            if (Api(current, "Menu")) return true;
        return false;
    }
    bool ImplicitScope(ExpressionSyntax expression) => expression is ThisExpressionSyntax ||
        expression is SimpleNameSyntax && model.GetSymbolInfo(expression).Symbol is IMethodSymbol m && IsMenu(m.ContainingType);
    static bool Declaration(string name) => name is "Config" or "Computed" or "Menu" or "Include" or
        "Add" or "Mount" or "Choice" or "Comment" or "Title" or "Member" or "Option" or "Require";

    readonly Dictionary<IMethodSymbol,bool> helperWrites = new(SymbolEqualityComparer.Default);
    readonly HashSet<StatementSyntax> deferred = [];

    bool Writes(SyntaxNode statement, SemanticModel semantic)
    {
        foreach (var node in BodyNodes(statement))
        {
            if (node is AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax left } &&
                left.Name.Identifier.ValueText is ("Value" or "Raw") && Api(semantic.GetTypeInfo(left.Expression).Type, "Config", "Symbol"))
                return true;
            if (node is not InvocationExpressionSyntax call || call.Expression is MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax })
                continue;
            if (semantic.GetSymbolInfo(call).Symbol is not IMethodSymbol helper || helper.DeclaringSyntaxReferences.Length == 0 ||
                helper.ContainingNamespace.ToDisplayString() == "CSConfig.Runtime" || helper.Parameters.Any(p => IsMenu(p.Type))) continue;
            if (!helperWrites.TryGetValue(helper, out bool writes))
            {
                if (!visiting.Add(helper)) continue;
                var definition = helper.DeclaringSyntaxReferences[0].GetSyntax();
                var body = definition switch {
                    MethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
                    LocalFunctionStatementSyntax f => (SyntaxNode?)f.Body ?? f.ExpressionBody,
                    _ => null
                };
                writes = body != null && Writes(body, compilation.GetSemanticModel(definition.SyntaxTree));
                visiting.Remove(helper);
                helperWrites[helper] = writes;
            }
            if (writes) return true;
        }
        return false;
    }

    string? EnclosingMenu(StatementSyntax statement)
    {
        var method = model.GetEnclosingSymbol(statement.SpanStart) as IMethodSymbol;
        var menus = method?.Parameters.Where(p => IsMenu(p.Type)).ToArray();
        return menus?.Length == 1 ? "@" + menus[0].Name :
            method?.MethodKind == MethodKind.Constructor && ObjectMenu(method.ContainingType) ? "this" : null;
    }

    internal void Lower(StatementSyntax statement, List<TextChange> changes)
    {
        if (statement.Ancestors().OfType<StatementSyntax>().Any(deferred.Contains)) return;
        if (statement is not IfStatementSyntax and not ExpressionStatementSyntax) return;
        if (Writes(statement, model) && !FindRoots(statement, model).Any() && EnclosingMenu(statement) is { } scope)
        {
            deferred.Add(statement);
            changes.Add(new(new(statement.SpanStart,0), $"global::CSConfig.Runtime.AuthorBranches.Run({scope}, () => {{ "));
            // Ordinary bool conditions execute unchanged. RuleValue also carries the module rank.
            foreach (var branch in BodyNodes(statement).OfType<IfStatementSyntax>())
                if (Api(model.GetTypeInfo(branch.Condition).Type,"RuleValue"))
                {
                    changes.Add(new(branch.IfKeyword.Span,"global::CSConfig.Runtime.AuthorBranches.When"));
                    changes.Add(new(branch.CloseParenToken.Span,", () => {"));
                    if (branch.Else != null) changes.Add(new(branch.Else.ElseKeyword.Span,"}, () => {"));
                    changes.Add(new(new(branch.Span.End,0),"});"));
                }
            changes.Add(new(new(statement.Span.End,0), " });"));
            return;
        }
        if (statement is IfStatementSyntax conditional) LowerDeclaration(conditional,changes);
    }

    void LowerDeclaration(IfStatementSyntax branch, List<TextChange> changes)
    {
        var statements = Leaves(branch.Statement).Concat(branch.Else == null ? [] : Leaves(branch.Else.Statement)).ToArray();
        var roots = new List<ExpressionSyntax>();
        var other = new List<StatementSyntax>();
        foreach (var statement in statements)
        {
            var found = FindRoots(statement, model).ToArray();
            if (found.Length == 0)
            {
                foreach (var call in BodyNodes(statement).OfType<InvocationExpressionSyntax>())
                {
                    if (call.Expression is not MemberAccessExpressionSyntax member) continue;
                    var type = model.GetTypeInfo(member.Expression).Type;
                    if (Api(type, "Config", "Choice", "Comment", "MenuScope", "IMenu") &&
                        member.Name.Identifier.ValueText is "Default" or "DefaultFrom" or "Prompt" or "VisibleWhen" or
                            "Help" or "Optional" or "DefaultMember" or "Range" or "Imply" or "Environment" or "ModuleSupport")
                        throw Error(call.GetLocation(), "put a conditional property on its declaration using its condition argument.");
                }
                if (statement is not EmptyStatementSyntax and not LocalFunctionStatementSyntax && !Writes(statement,model)) other.Add(statement);
            }
            roots.AddRange(found);
        }
        string scope;
        if (roots.Count == 0)
        {
            // Empty configuration groups still appear in the source inventory. Capture their setting read too.
            if (model.GetEnclosingSymbol(branch.SpanStart) is not IMethodSymbol owner ||
                EnclosingMenu(branch) == null ||
                !branch.Condition.DescendantNodesAndSelf().OfType<MemberAccessExpressionSyntax>().Any(read =>
                    (read.Name.Identifier.ValueText is ("Value" or "Raw") && Api(model.GetTypeInfo(read.Expression).Type, "Symbol", "Config", "Computed")) ||
                    (read.Name.Identifier.ValueText == "Is" && Api(model.GetTypeInfo(read.Expression).Type, "Choice")))) return;
            if (statements.Length != 0)
                throw Error(branch.GetLocation(), "this setting is read during declaration registration; use a menu declaration in the branch or move the calculation into a value callback.");
            scope = EnclosingMenu(branch)!;
        }
        else if (roots.All(ImplicitScope))
        {
            scope = "this";
        }
        else
        {
            var first = roots[0];
            var symbol = model.GetSymbolInfo(first).Symbol;
            if (symbol is not ILocalSymbol and not IParameterSymbol || first is not IdentifierNameSyntax ||
                roots.Any(r => r is not IdentifierNameSyntax || !SymbolEqualityComparer.Default.Equals(symbol, model.GetSymbolInfo(r).Symbol)) ||
                symbol.Locations.Any(l => l.SourceTree == tree && branch.Span.Contains(l.SourceSpan)))
                throw Error(branch.GetLocation(), "use one existing local or parameter as the menu scope of this conditional declaration.");
            scope = first.ToString();
        }
        if (other.Count != 0) throw Error(other[0].GetLocation(),
            "a conditional menu body may only register declarations; move ordinary executable statements into a separate C# function or condition.");
        if (branch.Condition.DescendantNodesAndSelf().Any(n => n is SingleVariableDesignationSyntax))
            throw Error(branch.Condition.GetLocation(), "a dynamic menu condition cannot introduce pattern or out variables for its declaration body.");
        foreach (var statement in statements)
            if (statement is not ExpressionStatementSyntax and not LocalDeclarationStatementSyntax and not EmptyStatementSyntax and not LocalFunctionStatementSyntax)
                throw Error(statement.GetLocation(), "use a declaration, block or nested if in a conditional menu body.");
        changes.Add(new(branch.IfKeyword.Span, $"global::CSConfig.Runtime.AuthorBranches.If({scope}, () =>"));
        changes.Add(new(new(branch.CloseParenToken.Span.End, 0), ", () => {"));
        if (branch.Else != null) changes.Add(new(branch.Else.ElseKeyword.Span, "}, () => {"));
        var ownerExpression = branch.Else == null ? OptionOwner(branch.Condition) : null;
        string end = ownerExpression == null ? "});" : $"}}, optionOwner: () => {ownerExpression});";
        changes.Add(new(new(branch.Span.End, 0), end));
    }

    string? OptionOwner(ExpressionSyntax condition)
    {
        if (condition is ParenthesizedExpressionSyntax group) return OptionOwner(group.Expression);
        if (condition is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax selection } test &&
            selection.Name.Identifier.ValueText == "Is" && Api(model.GetTypeInfo(selection.Expression).Type, "Choice") &&
            test.ArgumentList.Arguments.Count == 1)
            return $"{selection.Expression}.SymbolFor({test.ArgumentList.Arguments[0].Expression})";
        if (condition is not BinaryExpressionSyntax comparison || !comparison.IsKind(SyntaxKind.EqualsExpression)) return null;
        return EnumCase(comparison.Left, comparison.Right) ?? EnumCase(comparison.Right, comparison.Left);

        string? EnumCase(ExpressionSyntax access, ExpressionSyntax value) =>
            access is MemberAccessExpressionSyntax member && member.Name.Identifier.ValueText == "Value" &&
            Api(model.GetTypeInfo(member.Expression).Type, "Choice") &&
            model.GetSymbolInfo(value).Symbol is IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum }
                ? $"{member.Expression}.SymbolFor({value})" : null;
    }

    static IEnumerable<StatementSyntax> Leaves(StatementSyntax statement)
    {
        if (statement is BlockSyntax block)
        {
            foreach (var child in block.Statements)
                foreach (var leaf in Leaves(child)) yield return leaf;
        }
        else if (statement is IfStatementSyntax branch)
        {
            foreach (var leaf in Leaves(branch.Statement)) yield return leaf;
            if (branch.Else != null)
                foreach (var leaf in Leaves(branch.Else.Statement)) yield return leaf;
        }
        else yield return statement;
    }

    IEnumerable<ExpressionSyntax> FindRoots(SyntaxNode body, SemanticModel semantic)
    {
        foreach (var call in BodyNodes(body).OfType<InvocationExpressionSyntax>())
        {
            if (call.Expression is SimpleNameSyntax implicitCall && Declaration(implicitCall.Identifier.ValueText) &&
                semantic.GetSymbolInfo(call).Symbol is IMethodSymbol implicitMethod && IsMenu(implicitMethod.ContainingType))
            {
                yield return implicitCall;
                continue;
            }
            if (call.Expression is MemberAccessExpressionSyntax member && Declaration(member.Name.Identifier.ValueText) &&
                IsMenu(semantic.GetTypeInfo(member.Expression).Type))
            {
                var info = semantic.GetSymbolInfo(call);
                if ((info.Symbol is IMethodSymbol method && IsMenu(method.ContainingType)) ||
                    info.CandidateSymbols.OfType<IMethodSymbol>().Any(m => IsMenu(m.ContainingType)))
                {
                    yield return member.Expression;
                    continue;
                }
            }
            // Resolve forwarding helpers by their actual method and the scope their body registers on.
            // A user method called Config or Menu has no special meaning.
            if (call.Expression is MemberAccessExpressionSyntax access && access.Expression is InvocationExpressionSyntax) continue;
            if (call.Expression is not IdentifierNameSyntax &&
                !call.ArgumentList.Arguments.Any(a => a.Expression is IdentifierNameSyntax && IsMenu(semantic.GetTypeInfo(a.Expression).Type))) continue;
            if (semantic.GetSymbolInfo(call).Symbol is not IMethodSymbol helper ||
                helper.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is not { } definition) continue;
            SyntaxNode? helperBody = definition switch {
                MethodDeclarationSyntax m => (SyntaxNode?)m.Body ?? m.ExpressionBody,
                LocalFunctionStatementSyntax f => (SyntaxNode?)f.Body ?? f.ExpressionBody,
                _ => null
            };
            if (helperBody == null || helper.ContainingNamespace.ToDisplayString() == "CSConfig.Runtime" ||
                (helper.MethodKind != MethodKind.LocalFunction && !helper.Parameters.Any(p => IsMenu(p.Type)))) continue;
            if (!visiting.Add(helper)) continue;
            var helperModel = definition.SyntaxTree == semantic.SyntaxTree ? semantic : compilation.GetSemanticModel(definition.SyntaxTree);
            var receivers = FindRoots(helperBody, helperModel).ToArray();
            visiting.Remove(helper);
            foreach (var receiver in receivers)
            {
                var receiverSymbol = helperModel.GetSymbolInfo(receiver).Symbol;
                if (receiverSymbol is IParameterSymbol parameter && SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, helper))
                {
                    var args = call.ArgumentList.Arguments;
                    var argument = args.FirstOrDefault(a => a.NameColon?.Name.Identifier.ValueText == parameter.Name) ??
                        args.ElementAtOrDefault(parameter.Ordinal);
                    if (argument == null) throw Error(call.GetLocation(), "pass the conditional menu scope explicitly to the declaration helper.");
                    yield return argument.Expression;
                }
                else if (helper.MethodKind == MethodKind.LocalFunction && definition.SyntaxTree == semantic.SyntaxTree &&
                    receiverSymbol?.Locations.Any(l => l.SourceTree == semantic.SyntaxTree && !definition.Span.Contains(l.SourceSpan)) == true)
                    yield return receiver;
                else throw Error(call.GetLocation(), "pass the menu scope to this declaration helper as an explicit parameter.");
            }
        }
    }
}
