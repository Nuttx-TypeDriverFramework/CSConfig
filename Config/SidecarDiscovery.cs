using System.Security.Cryptography;
using System.Text;
using CSConfig.Runtime;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CSConfig.Config;

internal readonly record struct DirStatSnapshot(string FullPath, long LastWriteTimeUtcTicks);

internal readonly record struct FileStatSnapshot(string FullPath, bool Exists, long Length, long LastWriteTimeUtcTicks);

internal sealed record DiscoveredSidecarFile(
    string LogicalSource,
    string FullPath,
    string RawText,
    long PreReadLength,
    long PreReadLastWriteTimeUtcTicks);

internal sealed record SidecarEntryDeclaration(string DeclaredType, bool HasMenuConstructor);

internal static class SidecarDiscovery
{
    private static readonly HashSet<string> ExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".svn", "temp", "build", "_build", "out", "bin", "obj",
        "cmakefiles", "node_modules", "vendor", "_deps", "generated"
    };

    internal static bool IsSidecarFileName(string name)
    {
        if (!name.StartsWith("CSConfig", StringComparison.Ordinal) ||
            !name.EndsWith(".cs", StringComparison.Ordinal))
            return false;
        if (name.Length == "CSConfig.cs".Length)
            return true;
        char sep = name["CSConfig".Length];
        if (sep is not ('.' or '-'))
            return false;
        int end = name.Length - ".cs".Length;
        if (end <= "CSConfig".Length + 1)
            return false;
        for (int i = "CSConfig".Length + 1; i < end; i++)
        {
            char c = name[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return false;
        }
        return true;
    }

    internal static List<DiscoveredSidecarFile> DiscoverFiles(
        IReadOnlyList<SidecarRootSpec> roots,
        List<DirStatSnapshot>? visitedDirs = null,
        bool deduplicatePaths = false,
        List<string>? absentRoots = null,
        List<string>? markerFiles = null)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenFullPaths = deduplicatePaths ? new HashSet<string>(cmp) : null;
        var results = new List<DiscoveredSidecarFile>();

        foreach (var spec in roots)
        {
            if (string.IsNullOrWhiteSpace(spec.RootDir))
                continue;
            string fullRoot = Path.GetFullPath(spec.RootDir);
            if (!Directory.Exists(fullRoot))
            {
                absentRoots?.Add(fullRoot);
                continue;
            }

            var excludedFullPaths = new HashSet<string>(cmp);
            if (spec.ExcludedRelativeSubpaths != null)
            {
                foreach (string rel in spec.ExcludedRelativeSubpaths)
                {
                    if (!string.IsNullOrWhiteSpace(rel))
                        excludedFullPaths.Add(Path.GetFullPath(Path.Combine(fullRoot, rel)));
                }
            }

            var stack = new Stack<string>();
            stack.Push(fullRoot);

            while (stack.Count > 0)
            {
                string folder = stack.Pop();
                visitedDirs?.Add(new DirStatSnapshot(folder, Directory.GetLastWriteTimeUtc(folder).Ticks));

                string[] subdirs = Directory.GetDirectories(folder);
                Array.Sort(subdirs, (a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));

                // Push in reverse so Pop visits in ascending ordinal order.
                for (int i = subdirs.Length - 1; i >= 0; i--)
                {
                    string sub = subdirs[i];
                    string name = Path.GetFileName(sub);
                    if (ExcludedDirs.Contains(name))
                        continue;
                    if (name.StartsWith('.') ||
                        name.StartsWith("build-", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("cmake-build-", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (excludedFullPaths.Count > 0 && excludedFullPaths.Contains(Path.GetFullPath(sub)))
                        continue;
                    if (spec.StopAtMarkerFile && !string.IsNullOrEmpty(spec.MarkerFileName))
                    {
                        string markerPath = Path.GetFullPath(Path.Combine(sub, spec.MarkerFileName));
                        if (File.Exists(markerPath))
                        {
                            markerFiles?.Add(markerPath);
                            continue;
                        }
                    }
                    stack.Push(sub);
                }

                string[] dirFiles = Directory.GetFiles(folder);
                Array.Sort(dirFiles, (a, b) => string.CompareOrdinal(Path.GetFileName(a), Path.GetFileName(b)));
                foreach (string file in dirFiles)
                {
                    string name = Path.GetFileName(file);
                    if (!IsSidecarFileName(name))
                        continue;
                    string fullFile = Path.GetFullPath(file);
                    if (seenFullPaths != null && !seenFullPaths.Add(fullFile))
                        continue;
                    string rel = Path.GetRelativePath(fullRoot, fullFile).Replace('\\', '/');
                    string logical = string.IsNullOrEmpty(spec.Prefix) ? rel : spec.Prefix + "/" + rel;
                    var preFi = new FileInfo(fullFile);
                    long preLength = preFi.Length;
                    long preTicks = preFi.LastWriteTimeUtc.Ticks;
                    string rawText = File.ReadAllText(fullFile, Encoding.UTF8);
                    results.Add(new DiscoveredSidecarFile(logical, fullFile, rawText, preLength, preTicks));
                }
            }
        }

        markerFiles?.Sort(StringComparer.Ordinal);
        return results;
    }

    internal static SidecarEntryDeclaration ResolveSingleEntryPoint(SyntaxTree tree, string diagnosticPath)
    {
        var root = tree.GetCompilationUnitRoot();
        var topLevelNamespaces = root.Members.OfType<BaseNamespaceDeclarationSyntax>().ToList();
        if (topLevelNamespaces.Count != 1)
        {
            var syntaxErr = tree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (syntaxErr != null)
                throw new InvalidDataException(syntaxErr.ToString());
            throw new InvalidDataException(
                $"{diagnosticPath}: expected one namespace and a Menu subclass, an IMenu constructor or a static Define entry");
        }

        var topLevelClasses = root.DescendantNodes()
            .OfType<ClassDeclarationSyntax>()
            .Where(cls => cls.Parent is BaseNamespaceDeclarationSyntax)
            .ToList();

        var menuSubclasses = topLevelClasses
            .Where(IsMenuSubclass)
            .ToList();

        ClassDeclarationSyntax? selected = null;
        bool hasMenuConstructor = false;

        if (menuSubclasses.Count > 0)
        {
            selected = menuSubclasses[0];
            hasMenuConstructor = true;
        }
        else
        {
            var staticClasses = topLevelClasses
                .Where(cls => cls.Modifiers.Any(SyntaxKind.StaticKeyword))
                .ToList();

            if (staticClasses.Count > 0)
            {
                var withDefine = staticClasses.Where(HasStaticDefineMethod).ToList();
                if (withDefine.Count == 1)
                {
                    selected = withDefine[0];
                    hasMenuConstructor = false;
                }
                else if (withDefine.Count == 0 && staticClasses.Count == 1)
                {
                    selected = staticClasses[0];
                    hasMenuConstructor = false;
                }
            }
            else
            {
                var ctorClasses = topLevelClasses
                    .Where(HasIMenuConstructor)
                    .ToList();

                if (ctorClasses.Count == 1)
                {
                    selected = ctorClasses[0];
                    hasMenuConstructor = true;
                }
                else if (ctorClasses.Count == 0)
                {
                    var defineClasses = topLevelClasses
                        .Where(HasStaticDefineMethod)
                        .ToList();
                    if (defineClasses.Count == 1)
                    {
                        selected = defineClasses[0];
                        hasMenuConstructor = false;
                    }
                }
            }
        }

        if (selected == null)
        {
            var syntaxErr = tree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (syntaxErr != null)
                throw new InvalidDataException(syntaxErr.ToString());
            throw new InvalidDataException(
                $"{diagnosticPath}: expected one namespace and a Menu subclass, an IMenu constructor or a static Define entry");
        }

        string ns = FormatNamespace(selected);
        if (string.IsNullOrEmpty(ns))
        {
            throw new InvalidDataException(
                $"{diagnosticPath}: expected one namespace and a Menu subclass, an IMenu constructor or a static Define entry");
        }

        return new SidecarEntryDeclaration(ns + "." + selected.Identifier.Text, hasMenuConstructor);
    }

    internal static void CollectDeclaredSymbolsAndChoiceEnums(
        SyntaxNode root,
        Dictionary<string, string> declaredKinds,
        List<string> enumBlocks)
    {
        foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            string? methodName = null;
            TypeSyntax? genericTypeArg = null;

            switch (call.Expression)
            {
                case MemberAccessExpressionSyntax { Name: GenericNameSyntax generic }:
                    methodName = generic.Identifier.ValueText;
                    if (generic.TypeArgumentList.Arguments.Count == 1)
                        genericTypeArg = generic.TypeArgumentList.Arguments[0];
                    break;
                case GenericNameSyntax generic:
                    methodName = generic.Identifier.ValueText;
                    if (generic.TypeArgumentList.Arguments.Count == 1)
                        genericTypeArg = generic.TypeArgumentList.Arguments[0];
                    break;
                case MemberAccessExpressionSyntax { Name: IdentifierNameSyntax ident }:
                    methodName = ident.Identifier.ValueText;
                    break;
                case IdentifierNameSyntax ident:
                    methodName = ident.Identifier.ValueText;
                    break;
            }

            if (methodName is "Config" or "Computed")
            {
                var nameExpr = FindArgumentExpression(call.ArgumentList, "name", 0);
                if (genericTypeArg != null && nameExpr != null &&
                    TryGetStringLiteral(nameExpr, out string symName) && IsSymbolName(symName))
                {
                    string kind = NormalizeConfigTypeName(genericTypeArg.ToString());
                    if (kind.Length > 0)
                        declaredKinds[symName] = kind;
                }
                else if (methodName == "Config" && nameExpr != null &&
                         TryGetStringLiteral(nameExpr, out string inferredSym) && IsSymbolName(inferredSym))
                {
                    var defaultExpr = FindArgumentExpression(call.ArgumentList, "defaultValue", 2)
                        ?? FindArgumentExpression(call.ArgumentList, "value", 2);
                    if (defaultExpr != null)
                    {
                        string inferred = InferTypeFromLiteralExpression(defaultExpr);
                        if (inferred.Length > 0)
                            declaredKinds[inferredSym] = inferred;
                    }
                }
            }
            else if (methodName == "Option")
            {
                var optionSymExpr = FindArgumentExpression(call.ArgumentList, "name", 1)
                    ?? FindArgumentExpression(call.ArgumentList, "symbol", 1);
                if (optionSymExpr != null &&
                    TryGetStringLiteral(optionSymExpr, out string optionSym) && IsSymbolName(optionSym))
                {
                    declaredKinds[optionSym] = "bool";
                }
            }
        }

        // Synthesize implicit choice enums on partial menu classes.
        var fileLevelEnums = root.DescendantNodes()
            .OfType<EnumDeclarationSyntax>()
            .Where(e => e.Parent is BaseNamespaceDeclarationSyntax or CompilationUnitSyntax)
            .Select(e => e.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            if (!cls.Modifiers.Any(SyntaxKind.PartialKeyword) ||
                cls.Modifiers.Any(SyntaxKind.StaticKeyword) ||
                cls.Modifiers.Any(SyntaxKind.AbstractKeyword))
            {
                continue;
            }

            var explicitEnums = new HashSet<string>(fileLevelEnums, StringComparer.Ordinal);
            foreach (var nestedEnum in cls.Members.OfType<EnumDeclarationSyntax>())
                explicitEnums.Add(nestedEnum.Identifier.ValueText);

            var enumOrder = new List<string>();
            var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var call in cls.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                string? name = call.Expression switch
                {
                    MemberAccessExpressionSyntax ma => ma.Name.Identifier.ValueText,
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    _ => null
                };
                if (name != "Option" || call.ArgumentList.Arguments.Count < 2)
                    continue;
                var optValExpr = FindArgumentExpression(call.ArgumentList, "value", 0);
                var optSymExpr = FindArgumentExpression(call.ArgumentList, "symbol", 1)
                    ?? FindArgumentExpression(call.ArgumentList, "name", 1);
                if (optSymExpr == null ||
                    !TryGetStringLiteral(optSymExpr, out string optSym) ||
                    !IsSymbolName(optSym))
                {
                    continue;
                }
                if (optValExpr is MemberAccessExpressionSyntax
                    {
                        Expression: IdentifierNameSyntax enumIdent,
                        Name: IdentifierNameSyntax memberIdent
                    })
                {
                    string enumName = enumIdent.Identifier.ValueText;
                    string memberName = memberIdent.Identifier.ValueText;
                    if (explicitEnums.Contains(enumName))
                        continue;
                    if (!groups.TryGetValue(enumName, out var list))
                    {
                        groups[enumName] = list = [];
                        enumOrder.Add(enumName);
                    }
                    if (!list.Contains(memberName, StringComparer.Ordinal))
                        list.Add(memberName);
                }
            }

            if (enumOrder.Count == 0)
                continue;

            string ns = FormatNamespace(cls);
            string accessibility = cls.Modifiers.Any(SyntaxKind.PublicKeyword) ? "public" : "internal";
            string sealedMod = cls.Modifiers.Any(SyntaxKind.SealedKeyword) ? "sealed " : "";
            if (!string.IsNullOrEmpty(ns))
            {
                enumBlocks.Add($"namespace {ns}");
                enumBlocks.Add("{");
            }
            enumBlocks.Add($"    {accessibility} {sealedMod}partial class {cls.Identifier.Text}");
            enumBlocks.Add("    {");
            foreach (string enumName in enumOrder)
                enumBlocks.Add($"        public enum {enumName} {{ {string.Join(", ", groups[enumName])} }}");
            enumBlocks.Add("    }");
            if (!string.IsNullOrEmpty(ns))
                enumBlocks.Add("}");
        }
    }

    internal static string BuildSymbolCatalogSource(
        IReadOnlyDictionary<string, string> declaredKinds,
        IReadOnlyList<string> enumBlocks) =>
        BuildSymbolCatalogSource(declaredKinds, enumBlocks, fallbackReferencedAliases: null, out _);

    internal static string BuildSymbolCatalogSource(
        IReadOnlyDictionary<string, string> declaredKinds,
        IReadOnlyList<string> enumBlocks,
        IReadOnlyDictionary<string, string>? fallbackReferencedAliases,
        out Dictionary<string, string> fieldNameToConfigName)
    {
        var aliasGroups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (string raw in declaredKinds.Keys)
        {
            string alias = ComputeSymbolAlias(raw);
            if (!aliasGroups.TryGetValue(alias, out var list))
                aliasGroups[alias] = list = [];
            list.Add(raw);
        }

        var emittedFields = new SortedDictionary<string, (string Kind, string RawName)>(StringComparer.Ordinal);
        fieldNameToConfigName = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var (alias, group) in aliasGroups)
        {
            foreach (string raw in group)
            {
                string fieldName = group.Count == 1 ? alias : raw;
                emittedFields[fieldName] = (declaredKinds[raw], raw);
                fieldNameToConfigName[fieldName] = raw;
            }
        }

        if (fallbackReferencedAliases != null)
        {
            foreach (var (alias, inferredKind) in fallbackReferencedAliases)
            {
                if (emittedFields.ContainsKey(alias))
                    continue;
                string externalName = Menu.SymbolName(alias);
                emittedFields[alias] = (inferredKind, externalName);
                fieldNameToConfigName[alias] = externalName;
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("namespace CSConfig.Runtime");
        sb.AppendLine("{");
        sb.AppendLine("public static class Symbols");
        sb.AppendLine("{");
        foreach (var (fieldName, (kind, rawName)) in emittedFields)
            sb.AppendLine($"    public static readonly Symbol<{kind}> {fieldName} = new({QuoteLiteral(rawName)});");
        sb.AppendLine("}");
        sb.AppendLine("}");
        foreach (string line in enumBlocks)
            sb.AppendLine(line);
        return sb.ToString();
    }

    internal static string BuildCatalogSource(
        string className,
        IEnumerable<(string Key, string QualifiedTypeName, bool UsesMenuFactory)> entries)
    {
        var sb = new StringBuilder();
        sb.AppendLine("using CSConfig.Runtime;");
        sb.AppendLine($"public static class {className}");
        sb.AppendLine("{");
        sb.AppendLine("    public static ConfigModule[] Modules() =>");
        sb.AppendLine("    [");
        foreach (var (key, typeName, usesMenuFactory) in entries)
        {
            string qualified = typeName.StartsWith("global::", StringComparison.Ordinal)
                ? typeName
                : "global::" + typeName;
            string factory = usesMenuFactory
                ? $"global::CSConfig.Runtime.MenuFactory<{qualified}>.Define"
                : $"{qualified}.Define";
            sb.AppendLine($"        new({QuoteLiteral(key)}, {factory}),");
        }
        sb.AppendLine("    ];");
        sb.AppendLine("}");
        return sb.ToString();
    }

    internal static string ComputeSymbolAlias(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        int i = 0;
        while (i < raw.Length)
        {
            if (char.IsAsciiLetter(raw[i]))
            {
                sb.Append(char.ToUpperInvariant(raw[i]));
                i++;
                while (i < raw.Length && char.IsAsciiLetterOrDigit(raw[i]))
                {
                    sb.Append(char.ToLowerInvariant(raw[i]));
                    i++;
                }
            }
            else if (char.IsAsciiDigit(raw[i]))
            {
                while (i < raw.Length && char.IsAsciiDigit(raw[i]))
                {
                    sb.Append(raw[i]);
                    i++;
                }
            }
            else
            {
                i++;
            }
        }
        string alias = sb.ToString();
        if (alias.Length == 0 || char.IsAsciiDigit(alias[0]))
            alias = "Value" + alias;
        return alias;
    }

    internal static string NormalizeConfigTypeName(string typeText)
    {
        string trimmed = typeText.Trim();
        int sep = Math.Max(trimmed.LastIndexOf('.'), trimmed.LastIndexOf(':'));
        if (sep >= 0)
            trimmed = trimmed[(sep + 1)..];
        return trimmed switch
        {
            "bool" or "Boolean" => "bool",
            "int" or "Int32" => "int",
            "string" or "String" => "string",
            "Hex" => "Hex",
            "Tristate" => "Tristate",
            _ => ""
        };
    }

    internal static string InferTypeFromLiteralExpression(ExpressionSyntax expr)
    {
        expr = UnwrapParentheses(expr);
        return expr switch
        {
            LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.TrueLiteralExpression) || lit.IsKind(SyntaxKind.FalseLiteralExpression) => "bool",
            LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.StringLiteralExpression) => "string",
            LiteralExpressionSyntax lit when lit.IsKind(SyntaxKind.NumericLiteralExpression) => "int",
            PrefixUnaryExpressionSyntax { Operand: LiteralExpressionSyntax lit } when lit.IsKind(SyntaxKind.NumericLiteralExpression) => "int",
            ObjectCreationExpressionSyntax { Type: var t } when NormalizeConfigTypeName(t.ToString()) == "Hex" => "Hex",
            MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "Tristate" } } => "Tristate",
            MemberAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name.Identifier.ValueText: "Tristate" } } => "Tristate",
            _ => ""
        };
    }

    internal static bool TryGetStringLiteral(ExpressionSyntax expr, out string value)
    {
        expr = UnwrapParentheses(expr);
        if (expr is LiteralExpressionSyntax lit && lit.IsKind(SyntaxKind.StringLiteralExpression))
        {
            value = lit.Token.ValueText;
            return value.Length > 0;
        }
        value = "";
        return false;
    }

    internal static ExpressionSyntax UnwrapParentheses(ExpressionSyntax expr)
    {
        while (expr is ParenthesizedExpressionSyntax paren)
            expr = paren.Expression;
        return expr;
    }

    internal static string QuoteLiteral(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    internal static string NormalizeNewlines(string text) =>
        text.Replace("\r\n", "\n").Replace('\r', '\n');

    internal static void AppendHashString(IncrementalHash sha, string value)
    {
        sha.AppendData(Encoding.UTF8.GetBytes(value));
        sha.AppendData([0]);
    }

    private static bool IsSymbolName(string value)
    {
        if (value.Length == 0)
            return false;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (!char.IsAsciiLetterOrDigit(c) && c != '_')
                return false;
        }
        return true;
    }

    private static ExpressionSyntax? FindArgumentExpression(
        ArgumentListSyntax args,
        string parameterName,
        int positionalIndex)
    {
        foreach (var arg in args.Arguments)
        {
            if (arg.NameColon != null &&
                string.Equals(arg.NameColon.Name.Identifier.ValueText, parameterName, StringComparison.Ordinal))
            {
                return arg.Expression;
            }
        }
        if (positionalIndex < args.Arguments.Count && args.Arguments[positionalIndex].NameColon == null)
            return args.Arguments[positionalIndex].Expression;
        return null;
    }

    private static bool IsMenuSubclass(ClassDeclarationSyntax cls)
    {
        if (cls.Modifiers.Any(SyntaxKind.AbstractKeyword) ||
            cls.Modifiers.Any(SyntaxKind.StaticKeyword) ||
            cls.BaseList == null)
        {
            return false;
        }
        foreach (var baseType in cls.BaseList.Types)
        {
            if (MatchesRuntimeType(baseType.Type, "Menu"))
                return true;
        }
        return false;
    }

    private static bool HasIMenuConstructor(ClassDeclarationSyntax cls)
    {
        if (cls.Modifiers.Any(SyntaxKind.AbstractKeyword) ||
            cls.Modifiers.Any(SyntaxKind.StaticKeyword))
        {
            return false;
        }
        if (cls.ParameterList is { Parameters.Count: 1 } primary &&
            MatchesRuntimeType(primary.Parameters[0].Type, "IMenu"))
        {
            return true;
        }
        foreach (var ctor in cls.Members.OfType<ConstructorDeclarationSyntax>())
        {
            if (ctor.Modifiers.Any(SyntaxKind.StaticKeyword))
                continue;
            if (ctor.ParameterList.Parameters.Count == 1 &&
                MatchesRuntimeType(ctor.ParameterList.Parameters[0].Type, "IMenu"))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasStaticDefineMethod(ClassDeclarationSyntax cls)
    {
        foreach (var method in cls.Members.OfType<MethodDeclarationSyntax>())
        {
            if (!method.Modifiers.Any(SyntaxKind.StaticKeyword))
                continue;
            if (method.Identifier.ValueText != "Define")
                continue;
            if (method.ParameterList.Parameters.Count == 1 &&
                MatchesRuntimeType(method.ParameterList.Parameters[0].Type, "IMenu"))
            {
                return true;
            }
        }
        return false;
    }

    private static bool MatchesRuntimeType(TypeSyntax? type, string shortName)
    {
        if (type == null)
            return false;
        return type switch
        {
            IdentifierNameSyntax id => id.Identifier.ValueText == shortName,
            QualifiedNameSyntax { Right: IdentifierNameSyntax r } q when r.Identifier.ValueText == shortName =>
                FormatNameValueText(q.Left) is "CSConfig.Runtime" or "global::CSConfig.Runtime",
            AliasQualifiedNameSyntax { Alias.Identifier.ValueText: "global", Name: IdentifierNameSyntax r } =>
                r.Identifier.ValueText == shortName,
            _ => false
        };
    }

    private static string FormatNamespace(SyntaxNode node)
    {
        var parts = node.Ancestors()
            .OfType<BaseNamespaceDeclarationSyntax>()
            .Reverse()
            .Select(ns => FormatNameText(ns.Name))
            .Where(name => name.Length > 0);
        return string.Join('.', parts);
    }

    private static string FormatNameText(NameSyntax name) => name switch
    {
        IdentifierNameSyntax id => id.Identifier.Text,
        QualifiedNameSyntax q => FormatNameText(q.Left) + "." + FormatNameText(q.Right),
        AliasQualifiedNameSyntax a => a.Alias.Identifier.Text + "::" + FormatNameText(a.Name),
        _ => name.ToString()
    };

    private static string FormatNameValueText(NameSyntax name) => name switch
    {
        IdentifierNameSyntax id => id.Identifier.ValueText,
        QualifiedNameSyntax q => FormatNameValueText(q.Left) + "." + FormatNameValueText(q.Right),
        AliasQualifiedNameSyntax a => a.Alias.Identifier.ValueText + "::" + FormatNameValueText(a.Name),
        _ => name.ToString()
    };
}
