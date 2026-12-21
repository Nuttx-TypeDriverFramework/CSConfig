using System.Numerics;
using System.Text;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace CSConfig.Runtime;

public static class RoslynCompiler
{
    public static readonly CSharpParseOptions ParseOptions =
        new(LanguageVersion.Preview, DocumentationMode.None);

    public static readonly SyntaxTree GlobalUsingsTree = CSharpSyntaxTree.ParseText(
        "global using System;\n" +
        "global using System.Collections.Generic;\n" +
        "global using System.IO;\n" +
        "global using System.Linq;\n" +
        "global using System.Threading;\n" +
        "global using System.Threading.Tasks;\n",
        options: ParseOptions,
        path: "__GlobalUsings.g.cs");

    private static readonly Lazy<PortableExecutableReference[]> CachedBaseReferences = new(() =>
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
        var paths = tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Append(typeof(IMenu).Assembly.Location)
            .Append(typeof(BigInteger).Assembly.Location)
            .Append(typeof(XDocument).Assembly.Location)
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(Path.GetFullPath)
            .Distinct(cmp)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
        return paths.Select(p => MetadataReference.CreateFromFile(p)).ToArray();
    });

    private static readonly Lazy<string[]> CachedSystemReferencePaths = new(() =>
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        string runtimeDir = Path.GetFullPath(Path.GetDirectoryName(typeof(object).Assembly.Location)!);
        string tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
        return tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(Path.GetFullPath)
            .Where(p => cmp.Equals(Path.GetDirectoryName(p), runtimeDir))
            .Append(Path.GetFullPath(typeof(BigInteger).Assembly.Location))
            .Append(Path.GetFullPath(typeof(XDocument).Assembly.Location))
            .Distinct(cmp)
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToArray();
    });

    private static readonly Lazy<PortableExecutableReference[]> CachedSystemReferences = new(() =>
        CachedSystemReferencePaths.Value.Select(p => MetadataReference.CreateFromFile(p)).ToArray());

    private static readonly Lazy<HashSet<string>> CachedTrustedPlatformAssemblySimpleNames = new(() =>
    {
        string tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") ?? "";
        return tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(Path.GetFileNameWithoutExtension)
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!;
    });

    private static readonly Lazy<HashSet<string>> CachedSystemReferenceSimpleNames = new(() =>
        CachedSystemReferencePaths.Value
            .Select(Path.GetFileNameWithoutExtension)
            .Where(static n => !string.IsNullOrWhiteSpace(n))
            .ToHashSet(StringComparer.OrdinalIgnoreCase)!);

    public static IReadOnlyList<PortableExecutableReference> BaseReferences => CachedBaseReferences.Value;
    public static IReadOnlyList<PortableExecutableReference> SystemReferences => CachedSystemReferences.Value;
    public static IReadOnlySet<string> SystemReferenceSimpleNames => CachedSystemReferenceSimpleNames.Value;
    public static IReadOnlySet<string> TrustedPlatformAssemblySimpleNames => CachedTrustedPlatformAssemblySimpleNames.Value;

    public static CSharpCompilation CreateCompilation(
        string assemblyName,
        IEnumerable<SyntaxTree> syntaxTrees,
        IEnumerable<MetadataReference>? extraReferences = null,
        OptimizationLevel optimizationLevel = OptimizationLevel.Release,
        bool systemReferencesOnly = false)
    {
        IReadOnlyList<PortableExecutableReference> baseRefs = systemReferencesOnly ? SystemReferences : BaseReferences;
        IEnumerable<MetadataReference> refs = extraReferences == null
            ? baseRefs
            : baseRefs.Concat(extraReferences);

        var options = new CSharpCompilationOptions(
            OutputKind.DynamicallyLinkedLibrary,
            optimizationLevel: optimizationLevel,
            nullableContextOptions: NullableContextOptions.Enable,
            deterministic: true,
            concurrentBuild: true);

        return CSharpCompilation.Create(
            assemblyName,
            syntaxTrees.Append(GlobalUsingsTree),
            refs,
            options);
    }

    public static void EmitAssembly(
        string assemblyName,
        IReadOnlyList<SyntaxTree> syntaxTrees,
        IEnumerable<MetadataReference>? extraReferences,
        IEnumerable<ResourceDescription>? manifestResources,
        Stream peStream,
        Func<string, string>? mapDiagnosticPath = null,
        bool systemReferencesOnly = false)
    {
        var compilation = CreateCompilation(assemblyName, syntaxTrees, extraReferences, OptimizationLevel.Release, systemReferencesOnly);
        var emitResult = compilation.Emit(peStream, manifestResources: manifestResources);
        if (!emitResult.Success)
        {
            var errors = emitResult.Diagnostics
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .Select(d => FormatDiagnostic(d, mapDiagnosticPath))
                .ToArray();
            throw new InvalidDataException(string.Join(Environment.NewLine, errors));
        }
    }

    public static void EmitAssemblyFromFiles(
        string assemblyName,
        IReadOnlyList<(string Path, string Source)> sources,
        IReadOnlyList<string> extraReferencePaths,
        Stream peStream,
        Func<string, string>? mapDiagnosticPath = null,
        bool systemReferencesOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assemblyName);
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(extraReferencePaths);
        ArgumentNullException.ThrowIfNull(peStream);

        var trees = new SyntaxTree[sources.Count];
        for (int i = 0; i < sources.Count; i++)
        {
            var (path, source) = sources[i];
            ArgumentNullException.ThrowIfNull(source);
            trees[i] = CSharpSyntaxTree.ParseText(
                SourceText.From(source, Encoding.UTF8),
                ParseOptions,
                path: path ?? string.Empty);
        }

        var cmp = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seenPaths = new HashSet<string>(cmp);
        IReadOnlyList<PortableExecutableReference> baseRefs = systemReferencesOnly ? SystemReferences : BaseReferences;
        foreach (var baseRef in baseRefs)
        {
            if (!string.IsNullOrWhiteSpace(baseRef.FilePath))
                seenPaths.Add(Path.GetFullPath(baseRef.FilePath));
        }

        var extraRefs = new List<MetadataReference>(extraReferencePaths.Count);
        foreach (string rawPath in extraReferencePaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;
            string fullPath = Path.GetFullPath(rawPath);
            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Metadata reference assembly not found: {fullPath}", fullPath);
            if (!seenPaths.Add(fullPath))
                continue;
            byte[] image = File.ReadAllBytes(fullPath);
            extraRefs.Add(MetadataReference.CreateFromImage(image, filePath: fullPath));
        }

        EmitAssembly(
            assemblyName,
            trees,
            extraRefs,
            manifestResources: null,
            peStream,
            mapDiagnosticPath,
            systemReferencesOnly);
    }

    private static string FormatDiagnostic(Diagnostic diagnostic, Func<string, string>? mapPath)
    {
        if (diagnostic.Location == Location.None)
            return $"{diagnostic.Id}: {diagnostic.GetMessage()}";

        var span = diagnostic.Location.GetMappedLineSpan();
        string path = mapPath != null ? mapPath(span.Path) : span.Path;
        int line = span.StartLinePosition.Line + 1;
        int col = span.StartLinePosition.Character + 1;
        return $"{path}({line},{col}): error {diagnostic.Id}: {diagnostic.GetMessage()}";
    }
}
