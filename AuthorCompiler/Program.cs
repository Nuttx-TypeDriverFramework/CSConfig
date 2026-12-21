using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CSConfig.AuthorCompiler;

internal static class Program
{
    static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine("Usage: CSConfig.AuthorCompiler <author-paths.txt> <generated-directory>");
            return 2;
        }
        try
        {
            Compile(args[0], args[1]);
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    static void Compile(string list, string output)
    {
        var paths = File.ReadLines(list).Where(p => !string.IsNullOrWhiteSpace(p)).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (paths.Any(p => !Path.IsPathFullyQualified(p)))
            throw new InvalidDataException("CSConfig author list requires absolute source paths.");
        var sources = paths.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), path: p)).ToArray();
        var globals = CSharpSyntaxTree.ParseText("global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;");
        var assembly = typeof(Program).Assembly;
        var api = assembly.GetManifestResourceNames().Where(n => n.StartsWith("api/", StringComparison.Ordinal)).Select(name =>
        {
            using var input = new StreamReader(assembly.GetManifestResourceStream(name)!);
            return CSharpSyntaxTree.ParseText(input.ReadToEnd(), path: name);
        });
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(System.Numerics.BigInteger).Assembly.Location).Distinct()
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("AuthorSources", sources.Concat(api).Append(globals), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var rendered = new Dictionary<string, string>();
        foreach (var tree in sources.Where(t => Path.GetFileName(t.FilePath) != "Symbols.g.cs"))
        {
            var root = tree.GetRoot();
            var syntaxError = tree.GetDiagnostics().FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
            if (syntaxError != null) throw new InvalidDataException(syntaxError.ToString());
            var directive = root.DescendantTrivia(descendIntoTrivia: true).FirstOrDefault(t => t.IsKind(SyntaxKind.IfDirectiveTrivia));
            if (directive.RawKind != 0)
                throw BranchBinder.Error(directive.GetLocation(), "conditional compilation in an author module is unsupported; use a C# condition.");
            var source = tree.GetText();
            var changes = new List<TextChange>();
            var binder = new BranchBinder(compilation, tree);
            foreach (var statement in root.DescendantNodes().OfType<StatementSyntax>())
                binder.Lower(statement, changes);
            // Token edits introduce no line breaks, so diagnostics and CallerLineNumber retain author lines.
            var mapped = "#nullable enable\n#line 1 \"" + tree.FilePath + "\"\n" + source.WithChanges(changes.OrderBy(c => c.Span.Start).ThenBy(c => c.Span.Length));
            rendered.Add($"module-{rendered.Count:D5}.g.cs", mapped);
        }
        Directory.CreateDirectory(output);
        foreach (var (name, content) in rendered)
        {
            string file = Path.Combine(output, name);
            if (!File.Exists(file) || File.ReadAllText(file) != content)
                File.WriteAllText(file, content, Encoding.UTF8);
        }
        foreach (var stale in Directory.EnumerateFiles(output, "module-*.g.cs"))
            if (!rendered.ContainsKey(Path.GetFileName(stale))) File.Delete(stale);
    }
}
