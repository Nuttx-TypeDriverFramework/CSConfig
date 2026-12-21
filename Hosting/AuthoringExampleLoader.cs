using System.Security.Cryptography;
using System.Text;
using CSConfig.Codegen;
using CSConfig.Config;
using CSConfig.Runtime;

namespace CSConfig.Hosting;

public static class AuthoringExampleLoader
{
    public static ConvertedConfig Load()
    {
        using var stream = typeof(AuthoringExampleLoader).Assembly.GetManifestResourceStream("CSConfig.AuthoringExample.cs")
            ?? throw new InvalidOperationException("Embedded authoring example resource is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        string sourceText = reader.ReadToEnd();
        string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceText)))[..12];
        string exampleDir = Path.Combine(CSConfigCache.Root, "examples", "sum-" + hash);
        string examplePath = Path.Combine(exampleDir, "CSConfig.cs");
        ArtifactStaging.PublishDirectory(exampleDir, staging =>
            File.WriteAllText(Path.Combine(staging, "CSConfig.cs"), sourceText, new UTF8Encoding(false)));
        var module = SidecarCompiler.CompileSingleFile(examplePath, "examples/Sum/CSConfig.cs");
        return ConvertedConfig.Load(new SidecarLoadOptions
        {
            EntrySource = module.Source,
            PrecompiledModules = [module]
        });
    }
}
