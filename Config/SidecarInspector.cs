using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using CSConfig.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynSymbol = Microsoft.CodeAnalysis.ISymbol;

namespace CSConfig.Config;

public static class SidecarInspector
{
    private static readonly ConcurrentDictionary<string, IReadOnlyList<(string Symbol, string LogicalSource)>> Cache =
        new(StringComparer.Ordinal);

    private sealed record EntryPoint(string LogicalSource, string FullyQualifiedType, bool UsesMenuFactory);

    private sealed class DeclaredSymbolInfo(string logicalSource)
    {
        public string LogicalSource { get; } = logicalSource;
        public string Type { get; set; } = "";
        public bool HasPrompt { get; set; }
        public bool IsComputed { get; set; }
        public bool InChoice { get; set; }
        public bool HasNonFalseDefault { get; set; }
    }

    private abstract record ConditionNode;
    private sealed record ConstCondition(bool Value) : ConditionNode;
    private sealed record SymbolCondition(string Symbol) : ConditionNode;
    private sealed record AndCondition(ConditionNode Left, ConditionNode Right) : ConditionNode;
    private sealed record OrCondition(ConditionNode Left, ConditionNode Right) : ConditionNode;

    private sealed record SelectionEdge(string TargetSymbol, IReadOnlyList<ConditionNode> Guards);

    private sealed class CollectibleInspectLoadContext() : AssemblyLoadContext(null, isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, typeof(IMenu).Assembly.GetName().Name, StringComparison.Ordinal))
                return typeof(IMenu).Assembly;
            return null;
        }
    }

    /// <summary>
    /// Discovers promptless boolean symbols declared under <paramref name="roots"/> that are not driven
    /// by software rules (such as prompted selectors, implies, computed values, or non-false defaults).
    /// Performs full Roslyn parsing, semantic analysis, and menu execution with zero regular expressions.
    /// </summary>
    public static IReadOnlyList<(string Symbol, string LogicalSource)> DiscoverUnselectedPromptlessBoolSymbols(
        IReadOnlyList<SidecarRootSpec> roots)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var files = SidecarDiscovery.DiscoverFiles(roots, visitedDirs: null, deduplicatePaths: true);
        if (files.Count == 0)
            return [];

        string hash = ComputeContentHash(files);
        return Cache.GetOrAdd(hash, _ => AnalyzeFiles(files, hash));
    }

    private static string ComputeContentHash(IReadOnlyList<DiscoveredSidecarFile> files)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        SidecarDiscovery.AppendHashString(sha, "CSConfig.SidecarInspector.v1");
        SidecarDiscovery.AppendHashString(sha, typeof(IMenu).Assembly.ManifestModule.ModuleVersionId.ToString("N"));
        foreach (var file in files)
        {
            SidecarDiscovery.AppendHashString(sha, file.LogicalSource);
            SidecarDiscovery.AppendHashString(sha, SidecarDiscovery.NormalizeNewlines(file.RawText));
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private static IReadOnlyList<(string Symbol, string LogicalSource)> AnalyzeFiles(
        IReadOnlyList<DiscoveredSidecarFile> files,
        string hash)
    {
        var trees = new SyntaxTree[files.Count];
        for (int i = 0; i < files.Count; i++)
        {
            trees[i] = CSharpSyntaxTree.ParseText(
                SourceText.From(files[i].RawText, Encoding.UTF8),
                RoslynCompiler.ParseOptions,
                path: files[i].LogicalSource);
            var syntaxErr = trees[i].GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (syntaxErr != null)
                throw new InvalidDataException(syntaxErr.ToString());
        }

        string symbolsCode = BuildSyntheticSymbolsSource(trees, out var symbolsFieldToConfigName);
        var symbolsTree = CSharpSyntaxTree.ParseText(
            SourceText.From(symbolsCode, Encoding.UTF8),
            RoslynCompiler.ParseOptions,
            path: "__InspectSymbols.g.cs");

        var stage1Trees = new SyntaxTree[trees.Length + 1];
        Array.Copy(trees, stage1Trees, trees.Length);
        stage1Trees[^1] = symbolsTree;

        var stage1 = RoslynCompiler.CreateCompilation(
            "SidecarInspectStage1_" + hash[..12],
            stage1Trees,
            optimizationLevel: OptimizationLevel.Debug);

        var entryPoints = DiscoverEntryPoints(stage1, trees);
        if (entryPoints.Count == 0)
            return [];

        var selectionEdges = CollectSemanticSelectionEdges(stage1, trees, symbolsFieldToConfigName);

        var loweredTrees = new SyntaxTree[trees.Length + 2];
        for (int i = 0; i < trees.Length; i++)
            loweredTrees[i] = SidecarCompiler.LowerTree(stage1, trees[i]);

        string catalogCode = SidecarDiscovery.BuildCatalogSource(
            "InspectWorkspaceDescriptions",
            entryPoints.Select(e => (e.LogicalSource, e.FullyQualifiedType, e.UsesMenuFactory)));
        loweredTrees[^2] = symbolsTree;
        loweredTrees[^1] = CSharpSyntaxTree.ParseText(
            SourceText.From(catalogCode, Encoding.UTF8),
            RoslynCompiler.ParseOptions,
            path: "__InspectCatalog.g.cs");

        var fullPathByLogical = files.ToDictionary(f => f.LogicalSource, f => f.FullPath, StringComparer.Ordinal);
        using var peStream = new MemoryStream();
        RoslynCompiler.EmitAssembly(
            "SidecarInspect_" + hash[..12],
            loweredTrees,
            extraReferences: null,
            manifestResources: null,
            peStream,
            mapDiagnosticPath: path => fullPathByLogical.TryGetValue(path, out string? full) ? full : path);

        var declared = new Dictionary<string, DeclaredSymbolInfo>(StringComparer.Ordinal);
        ExecuteModulesIntoDeclarations(peStream.ToArray(), declared, selectionEdges);

        return FilterUnselectedPromptlessBools(declared, selectionEdges);
    }

    private static string BuildSyntheticSymbolsSource(
        SyntaxTree[] trees,
        out Dictionary<string, string> fieldNameToConfigName)
    {
        var declaredKinds = new Dictionary<string, string>(StringComparer.Ordinal);
        var referencedAliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var enumBlocks = new List<string>();

        foreach (var tree in trees)
        {
            var root = tree.GetRoot();
            SidecarDiscovery.CollectDeclaredSymbolsAndChoiceEnums(root, declaredKinds, enumBlocks);
            CollectReferencedSymbolsAliases(root, referencedAliases);
        }

        return SidecarDiscovery.BuildSymbolCatalogSource(
            declaredKinds,
            enumBlocks,
            referencedAliases,
            out fieldNameToConfigName);
    }

    private static void CollectReferencedSymbolsAliases(SyntaxNode root, Dictionary<string, string> referencedAliases)
    {
        foreach (var member in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
        {
            bool isSymbolsReceiver = member.Expression is IdentifierNameSyntax { Identifier.ValueText: "Symbols" } ||
                member.Expression is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Symbols" };
            if (!isSymbolsReceiver)
                continue;

            string alias = member.Name.Identifier.ValueText;
            string inferred = "bool";
            if (member.Parent is MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Value" } valueAccess)
            {
                if (valueAccess.Parent is BinaryExpressionSyntax bin)
                {
                    var other = ReferenceEquals(bin.Left, valueAccess) ? bin.Right : bin.Left;
                    string otherKind = SidecarDiscovery.InferTypeFromLiteralExpression(other);
                    if (otherKind is "string" or "int" or "Hex" or "Tristate")
                        inferred = otherKind;
                }
            }

            if (!referencedAliases.TryGetValue(alias, out string? existing) || existing == "bool")
                referencedAliases[alias] = inferred;
        }
    }

    private static List<EntryPoint> DiscoverEntryPoints(CSharpCompilation compilation, SyntaxTree[] trees)
    {
        var entries = new List<EntryPoint>();
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();
            foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                if (model.GetDeclaredSymbol(cls) is not { } typeSym)
                    continue;
                if (typeSym.IsAbstract && !typeSym.IsStatic)
                    continue;

                string fqn = typeSym.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (DerivesFromMenu(typeSym) && typeSym.InstanceConstructors.Any(c => c.Parameters.Length == 0))
                {
                    entries.Add(new EntryPoint(tree.FilePath, fqn, UsesMenuFactory: true));
                    continue;
                }
                if (!typeSym.IsStatic && typeSym.InstanceConstructors.Any(c =>
                        c.Parameters.Length == 1 && IsIMenuType(c.Parameters[0].Type)))
                {
                    entries.Add(new EntryPoint(tree.FilePath, fqn, UsesMenuFactory: true));
                    continue;
                }
                if (typeSym.GetMembers("Define").OfType<IMethodSymbol>().Any(m =>
                        m.IsStatic && m.Parameters.Length == 1 && IsIMenuType(m.Parameters[0].Type)))
                {
                    entries.Add(new EntryPoint(tree.FilePath, fqn, UsesMenuFactory: false));
                }
            }
        }
        return entries;
    }

    private static List<SelectionEdge> CollectSemanticSelectionEdges(
        CSharpCompilation compilation,
        SyntaxTree[] trees,
        Dictionary<string, string> symbolsFieldToConfigName)
    {
        var varToConfigNames = new Dictionary<RoslynSymbol, HashSet<string>>(SymbolEqualityComparer.Default);
        var copyEdges = new List<(RoslynSymbol Target, RoslynSymbol Source)>();

        void AddMapping(RoslynSymbol? sym, string configName)
        {
            if (sym == null || string.IsNullOrEmpty(configName))
                return;
            if (!varToConfigNames.TryGetValue(sym, out var set))
                varToConfigNames[sym] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(configName);
        }

        // Pass 1: Bind local variables, fields, and properties to the config symbol names they represent.
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();

            foreach (var prop in root.DescendantNodes().OfType<PropertyDeclarationSyntax>())
            {
                if (prop.Initializer?.Value is not { } initExpr)
                    continue;
                var propSym = model.GetDeclaredSymbol(prop);
                if (TryResolveConfigOrigin(initExpr, model, symbolsFieldToConfigName, out string? name, out var srcSym))
                {
                    if (name != null)
                        AddMapping(propSym, name);
                    else if (srcSym != null && propSym != null)
                        copyEdges.Add((propSym, srcSym));
                }
                else if (propSym != null && IsConfigType(propSym.Type) &&
                         SidecarDiscovery.UnwrapParentheses(initExpr) is BaseObjectCreationExpressionSyntax)
                {
                    AddMapping(propSym, Menu.SymbolName(propSym.Name));
                }
            }

            foreach (var decl in root.DescendantNodes().OfType<VariableDeclaratorSyntax>())
            {
                if (decl.Initializer?.Value is not { } initExpr)
                    continue;
                var varSym = model.GetDeclaredSymbol(decl);
                if (TryResolveConfigOrigin(initExpr, model, symbolsFieldToConfigName, out string? name, out var srcSym))
                {
                    if (name != null)
                        AddMapping(varSym, name);
                    else if (srcSym != null && varSym != null)
                        copyEdges.Add((varSym, srcSym));
                }
            }

            foreach (var assign in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                var leftSym = model.GetSymbolInfo(assign.Left).Symbol;
                if (leftSym is not (ILocalSymbol or IFieldSymbol or IPropertySymbol))
                    continue;
                if (TryResolveConfigOrigin(assign.Right, model, symbolsFieldToConfigName, out string? name, out var srcSym))
                {
                    if (name != null)
                        AddMapping(leftSym, name);
                    else if (srcSym != null)
                        copyEdges.Add((leftSym, srcSym));
                }
            }
        }

        // Propagate variable-to-variable copies (e.g. `Prop = local;`) to a fixed point.
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (target, source) in copyEdges)
            {
                if (!varToConfigNames.TryGetValue(source, out var srcNames))
                    continue;
                if (!varToConfigNames.TryGetValue(target, out var dstNames))
                    varToConfigNames[target] = dstNames = new HashSet<string>(StringComparer.Ordinal);
                foreach (string name in srcNames)
                {
                    if (dstNames.Add(name))
                        changed = true;
                }
            }
        }

        // Pass 2: Collect every `.Value = ...` / `.Raw = ...` selection assignment on Config<T> or Symbol<T>.
        var edges = new List<SelectionEdge>();
        foreach (var tree in trees)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();

            foreach (var assign in root.DescendantNodes().OfType<AssignmentExpressionSyntax>())
            {
                if (assign.Left is not MemberAccessExpressionSyntax left ||
                    left.Name.Identifier.ValueText is not ("Value" or "Raw"))
                    continue;

                var receiverType = model.GetTypeInfo(left.Expression).Type;
                if (!IsConfigOrSymbolType(receiverType))
                    continue;

                if (IsConstantFalseAssignment(assign.Right))
                    continue;

                var targets = ResolveSymbolNames(left.Expression, model, varToConfigNames, symbolsFieldToConfigName);
                if (targets.Count == 0)
                    continue;

                var guards = ExtractEnclosingGuards(assign, model, varToConfigNames, symbolsFieldToConfigName);
                foreach (string target in targets)
                    edges.Add(new SelectionEdge(target, guards));
            }
        }

        return edges;
    }

    private static bool TryResolveConfigOrigin(
        ExpressionSyntax expr,
        SemanticModel model,
        Dictionary<string, string> symbolsFieldToConfigName,
        out string? configName,
        out RoslynSymbol? aliasSymbol)
    {
        configName = null;
        aliasSymbol = null;

        // Peel fluent builder chains such as `this.Config<bool>("FOO").Help("a; b").Default(false)`
        ExpressionSyntax cur = SidecarDiscovery.UnwrapParentheses(expr);
        while (cur is InvocationExpressionSyntax inv)
        {
            if (IsConfigOrSymbolFactoryCall(inv, model, out string? createdName))
            {
                configName = createdName;
                return true;
            }
            if (inv.Expression is MemberAccessExpressionSyntax ma)
            {
                cur = SidecarDiscovery.UnwrapParentheses(ma.Expression);
                continue;
            }
            break;
        }

        if (cur is BaseObjectCreationExpressionSyntax creation &&
            IsSymbolType(model.GetTypeInfo(creation).Type) &&
            creation.ArgumentList?.Arguments.Count >= 1)
        {
            var constant = model.GetConstantValue(creation.ArgumentList.Arguments[0].Expression);
            if (constant.HasValue && constant.Value is string lit && lit.Length > 0)
            {
                configName = lit;
                return true;
            }
        }

        var sym = model.GetSymbolInfo(cur).Symbol;
        if (sym is IFieldSymbol field && IsSymbolsStaticClass(field.ContainingType) &&
            symbolsFieldToConfigName.TryGetValue(field.Name, out string? mapped))
        {
            configName = mapped;
            return true;
        }

        if (sym is ILocalSymbol or IFieldSymbol or IPropertySymbol && IsConfigOrSymbolType(model.GetTypeInfo(cur).Type))
        {
            aliasSymbol = sym;
            return true;
        }

        return false;
    }

    private static bool IsConfigOrSymbolFactoryCall(
        InvocationExpressionSyntax call,
        SemanticModel model,
        out string? configName)
    {
        configName = null;
        if (model.GetSymbolInfo(call).Symbol is not IMethodSymbol method)
            return false;
        if (method.ContainingNamespace?.ToDisplayString() != "CSConfig.Runtime")
            return false;
        if (method.Name is not ("Config" or "Computed" or "Member" or "Option"))
            return false;

        int argIndex = method.Name == "Option" ? 1 : 0;
        if (call.ArgumentList.Arguments.Count <= argIndex)
            return false;
        var constant = model.GetConstantValue(call.ArgumentList.Arguments[argIndex].Expression);
        if (constant.HasValue && constant.Value is string lit && lit.Length > 0)
        {
            configName = lit;
            return true;
        }
        return false;
    }

    private static bool IsConstantFalseAssignment(ExpressionSyntax right)
    {
        var expr = SidecarDiscovery.UnwrapParentheses(right);
        return expr switch
        {
            LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.FalseLiteralExpression) => true,
            LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression) &&
                                             string.Equals(lit.Token.ValueText, "n", StringComparison.Ordinal) => true,
            MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "Tristate" }, Name.Identifier.ValueText: "No" } => true,
            _ => false
        };
    }

    private static HashSet<string> ResolveSymbolNames(
        ExpressionSyntax expr,
        SemanticModel model,
        Dictionary<RoslynSymbol, HashSet<string>> varToConfigNames,
        Dictionary<string, string> symbolsFieldToConfigName)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        expr = SidecarDiscovery.UnwrapParentheses(expr);

        if (expr is BaseObjectCreationExpressionSyntax creation &&
            IsSymbolType(model.GetTypeInfo(creation).Type) &&
            creation.ArgumentList?.Arguments.Count >= 1)
        {
            var constant = model.GetConstantValue(creation.ArgumentList.Arguments[0].Expression);
            if (constant.HasValue && constant.Value is string lit && lit.Length > 0)
                result.Add(lit);
            return result;
        }

        var sym = model.GetSymbolInfo(expr).Symbol;
        if (sym is IFieldSymbol field && IsSymbolsStaticClass(field.ContainingType) &&
            symbolsFieldToConfigName.TryGetValue(field.Name, out string? mapped))
        {
            result.Add(mapped);
            return result;
        }

        if (sym != null && varToConfigNames.TryGetValue(sym, out var mappedSet))
        {
            foreach (string s in mappedSet)
                result.Add(s);
        }

        return result;
    }

    private static List<ConditionNode> ExtractEnclosingGuards(
        SyntaxNode node,
        SemanticModel model,
        Dictionary<RoslynSymbol, HashSet<string>> varToConfigNames,
        Dictionary<string, string> symbolsFieldToConfigName)
    {
        var guards = new List<ConditionNode>();
        SyntaxNode? child = node;
        for (SyntaxNode? cur = node.Parent; cur != null; child = cur, cur = cur.Parent)
        {
            if (cur is IfStatementSyntax ifStmt)
            {
                bool inElse = ifStmt.Else != null && child != null && ifStmt.Else.Span.Contains(child.Span);
                // In `else`, `!cond` can hold whenever `cond` can be false, which is always possible.
                guards.Add(inElse
                    ? new ConstCondition(true)
                    : BuildConditionNode(ifStmt.Condition, model, varToConfigNames, symbolsFieldToConfigName));
            }
            else if (cur is InvocationExpressionSyntax inv &&
                     model.GetSymbolInfo(inv).Symbol is IMethodSymbol m &&
                     m.ContainingNamespace?.ToDisplayString() == "CSConfig.Runtime" &&
                     m.ContainingType?.Name == "AuthorBranches" &&
                     m.Name is "If" or "When")
            {
                int condIndex = m.Name == "If" ? 1 : 0;
                int yesIndex = m.Name == "If" ? 2 : 1;
                if (inv.ArgumentList.Arguments.Count > yesIndex &&
                    child != null &&
                    inv.ArgumentList.Arguments[yesIndex].Span.Contains(child.Span))
                {
                    var condExpr = inv.ArgumentList.Arguments[condIndex].Expression;
                    if (condExpr is LambdaExpressionSyntax lambda && lambda.ExpressionBody != null)
                        condExpr = lambda.ExpressionBody;
                    guards.Add(BuildConditionNode(condExpr, model, varToConfigNames, symbolsFieldToConfigName));
                }
            }
        }
        return guards;
    }

    private static ConditionNode BuildConditionNode(
        ExpressionSyntax expr,
        SemanticModel model,
        Dictionary<RoslynSymbol, HashSet<string>> varToConfigNames,
        Dictionary<string, string> symbolsFieldToConfigName)
    {
        expr = SidecarDiscovery.UnwrapParentheses(expr);

        if (expr is LiteralExpressionSyntax lit)
        {
            if (lit.IsKind(SyntaxKind.TrueLiteralExpression))
                return new ConstCondition(true);
            if (lit.IsKind(SyntaxKind.FalseLiteralExpression))
                return new ConstCondition(false);
        }

        if (expr is PrefixUnaryExpressionSyntax unary && unary.IsKind(SyntaxKind.LogicalNotExpression))
        {
            // Negation of any symbol or boolean can be satisfied when the inner symbol is off ("n").
            return new ConstCondition(true);
        }

        if (expr is BinaryExpressionSyntax bin)
        {
            if (bin.IsKind(SyntaxKind.LogicalAndExpression))
            {
                return new AndCondition(
                    BuildConditionNode(bin.Left, model, varToConfigNames, symbolsFieldToConfigName),
                    BuildConditionNode(bin.Right, model, varToConfigNames, symbolsFieldToConfigName));
            }
            if (bin.IsKind(SyntaxKind.LogicalOrExpression))
            {
                return new OrCondition(
                    BuildConditionNode(bin.Left, model, varToConfigNames, symbolsFieldToConfigName),
                    BuildConditionNode(bin.Right, model, varToConfigNames, symbolsFieldToConfigName));
            }
        }

        if (expr is MemberAccessExpressionSyntax ma && ma.Name.Identifier.ValueText is "Value" or "Raw" &&
            IsConfigOrSymbolType(model.GetTypeInfo(ma.Expression).Type))
        {
            var names = ResolveSymbolNames(ma.Expression, model, varToConfigNames, symbolsFieldToConfigName);
            if (names.Count == 1)
                return new SymbolCondition(names.First());
            if (names.Count > 1)
            {
                ConditionNode combined = new ConstCondition(false);
                foreach (string name in names)
                    combined = new OrCondition(combined, new SymbolCondition(name));
                return combined;
            }
        }

        // Conservative fallback for comparisons or arbitrary expressions: may be satisfied by software config.
        return new ConstCondition(true);
    }

    private static void ExecuteModulesIntoDeclarations(
        byte[] assemblyBytes,
        Dictionary<string, DeclaredSymbolInfo> declared,
        List<SelectionEdge> selectionEdges)
    {
        var alc = new CollectibleInspectLoadContext();
        try
        {
            using var ms = new MemoryStream(assemblyBytes, writable: false);
            var assembly = alc.LoadFromStream(ms);
            var entry = assembly.GetType("InspectWorkspaceDescriptions", throwOnError: true)!;
            var getter = entry.GetMethod("Modules", BindingFlags.Public | BindingFlags.Static)!
                .CreateDelegate<Func<ConfigModule[]>>();
            var modules = getter();

            foreach (var mod in modules)
            {
                var builder = new SidecarBuilder();
                mod.Define(builder);

                string? currentSymbol = null;
                var choiceIsValueStack = new Stack<bool>();
                foreach (var stmt in builder.Statements)
                {
                    switch (stmt.Keyword)
                    {
                        case "config":
                        case "menuconfig":
                            currentSymbol = stmt.Text;
                            if (!string.IsNullOrEmpty(currentSymbol))
                            {
                                if (!declared.TryGetValue(currentSymbol, out var info))
                                    declared[currentSymbol] = info = new DeclaredSymbolInfo(mod.Source);
                                if (choiceIsValueStack.Count > 0 && !choiceIsValueStack.Peek())
                                    info.InChoice = true;
                            }
                            break;
                        case "candidate":
                            currentSymbol = stmt.Text;
                            if (!string.IsNullOrEmpty(currentSymbol))
                            {
                                if (!declared.TryGetValue(currentSymbol, out var info))
                                    declared[currentSymbol] = info = new DeclaredSymbolInfo(mod.Source);
                                info.InChoice = true;
                            }
                            break;
                        case "choice":
                            choiceIsValueStack.Push(stmt.ChoiceKey != null);
                            currentSymbol = null;
                            break;
                        case "endchoice":
                            if (choiceIsValueStack.Count > 0)
                                choiceIsValueStack.Pop();
                            currentSymbol = null;
                            break;
                        case "menu":
                        case "if":
                        case "endmenu":
                        case "endif":
                        case "include":
                        case "mount":
                        case "comment":
                            currentSymbol = null;
                            break;
                        case "bool":
                        case "boolean":
                        case "int":
                        case "hex":
                        case "tristate":
                        case "string":
                            if (currentSymbol != null && declared.TryGetValue(currentSymbol, out var typedInfo))
                            {
                                typedInfo.Type = stmt.Keyword == "boolean" ? "bool" : stmt.Keyword;
                                if (!string.IsNullOrEmpty(stmt.Text))
                                    typedInfo.HasPrompt = true;
                            }
                            break;
                        case "def_bool":
                        case "def_tristate":
                            if (currentSymbol != null && declared.TryGetValue(currentSymbol, out var defInfo))
                            {
                                defInfo.Type = stmt.Keyword[4..];
                                if (IsNonFalseDefault(stmt))
                                    defInfo.HasNonFalseDefault = true;
                            }
                            break;
                        case "prompt":
                            if (currentSymbol != null && declared.TryGetValue(currentSymbol, out var promptInfo) &&
                                !string.IsNullOrEmpty(stmt.Text))
                            {
                                promptInfo.HasPrompt = true;
                            }
                            break;
                        case "computed":
                            if (currentSymbol != null && declared.TryGetValue(currentSymbol, out var compInfo))
                                compInfo.IsComputed = true;
                            break;
                        case "default":
                            if (currentSymbol != null && declared.TryGetValue(currentSymbol, out var dInfo) &&
                                IsNonFalseDefault(stmt))
                            {
                                dInfo.HasNonFalseDefault = true;
                            }
                            break;
                        case "imply":
                            if (currentSymbol != null && !string.IsNullOrEmpty(stmt.Text))
                            {
                                selectionEdges.Add(new SelectionEdge(
                                    stmt.Text,
                                    [new SymbolCondition(currentSymbol)]));
                            }
                            break;
                    }
                }
            }
        }
        finally
        {
            alc.Unload();
        }
    }

    private static bool IsNonFalseDefault(Statement stmt)
    {
        if (stmt.Value == null)
            return false;
        bool readAnySymbol = false;
        var probeCtx = new RuleContext
        {
            Resolve = _ =>
            {
                readAnySymbol = true;
                return "n";
            }
        };
        var previous = RuleContext.Active;
        RuleContext.Active = probeCtx;
        try
        {
            string val = stmt.Value(probeCtx);
            return readAnySymbol || !string.Equals(val, "n", StringComparison.Ordinal);
        }
        catch
        {
            return true;
        }
        finally
        {
            RuleContext.Active = previous;
        }
    }

    private static IReadOnlyList<(string Symbol, string LogicalSource)> FilterUnselectedPromptlessBools(
        Dictionary<string, DeclaredSymbolInfo> declared,
        List<SelectionEdge> selectionEdges)
    {
        var promptlessCandidates = new HashSet<string>(StringComparer.Ordinal);
        var softwareDriven = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (sym, info) in declared)
        {
            bool isPromptlessBoolCandidate =
                info.Type == "bool" &&
                !info.HasPrompt &&
                !info.IsComputed &&
                !info.InChoice &&
                !info.HasNonFalseDefault;

            if (isPromptlessBoolCandidate)
                promptlessCandidates.Add(sym);
            else
                softwareDriven.Add(sym);
        }

        bool IsSoftwareDriven(string sym) => !declared.ContainsKey(sym) || softwareDriven.Contains(sym);

        bool Eval(ConditionNode node) => node switch
        {
            ConstCondition c => c.Value,
            SymbolCondition s => IsSoftwareDriven(s.Symbol),
            AndCondition a => Eval(a.Left) && Eval(a.Right),
            OrCondition o => Eval(o.Left) || Eval(o.Right),
            _ => true
        };

        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var edge in selectionEdges)
            {
                if (softwareDriven.Contains(edge.TargetSymbol))
                    continue;
                if (edge.Guards.All(Eval))
                {
                    softwareDriven.Add(edge.TargetSymbol);
                    changed = true;
                }
            }
        }

        return promptlessCandidates
            .Where(sym => !softwareDriven.Contains(sym))
            .OrderBy(sym => sym, StringComparer.Ordinal)
            .Select(sym => (sym, declared[sym].LogicalSource))
            .ToArray();
    }

    private static bool DerivesFromMenu(ITypeSymbol? type)
    {
        for (var cur = type; cur != null; cur = cur.BaseType)
        {
            if (cur.Name == "Menu" && cur.ContainingNamespace?.ToDisplayString() == "CSConfig.Runtime")
                return true;
        }
        return false;
    }

    private static bool IsIMenuType(ITypeSymbol? type) =>
        type?.Name == "IMenu" && type.ContainingNamespace?.ToDisplayString() == "CSConfig.Runtime";

    private static bool IsConfigType(ITypeSymbol? type) =>
        type?.Name == "Config" && type.ContainingNamespace?.ToDisplayString() == "CSConfig.Runtime";

    private static bool IsSymbolType(ITypeSymbol? type) =>
        type?.Name == "Symbol" && type.ContainingNamespace?.ToDisplayString() == "CSConfig.Runtime";

    private static bool IsConfigOrSymbolType(ITypeSymbol? type) =>
        type?.ContainingNamespace?.ToDisplayString() == "CSConfig.Runtime" &&
        type.Name is "Config" or "Symbol";

    private static bool IsSymbolsStaticClass(ITypeSymbol? type) =>
        type?.Name == "Symbols" && type.ContainingNamespace?.ToDisplayString() == "CSConfig.Runtime";
}
