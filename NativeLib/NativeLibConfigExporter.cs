using System.Text;
using System.Text.Json;
using CSConfig.Codegen;
using CSConfig.Config;
using CSConfig.Hosting;
using CSConfig.Runtime;

namespace CSConfig.NativeLib;

public sealed class NativeLibConfigExporter : IConfigExporter
{
    public static NativeLibConfigExporter Instance { get; } = new();

    private static readonly IReadOnlySet<string> EmptyExcluded = new HashSet<string>(StringComparer.Ordinal);

    public ISymbolFormat SymbolFormat => NativeLibSymbolFormat.Instance;
    public IReadOnlySet<string> BaselineExcludedSymbols => EmptyExcluded;

    public LoadedBaseline ReadBaseline(string baselinePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baselinePath);
        if (!string.Equals(Path.GetExtension(baselinePath), ".csconfig", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Unsupported baseline file '{baselinePath}'. Expected a .csconfig file.");

        var file = ConvertedConfig.ReadBaselineFile(baselinePath, SymbolFormat);
        var jsonValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, val) in file.Values)
            jsonValues.Add(SymbolFormat.StripPrefix(key), val);

        return new LoadedBaseline(
            Values: null,
            RawSettings: null,
            Choices: file.Choices,
            JsonValues: jsonValues,
            ValuesAreDecoded: true,
            EnforceHardwareLocks: false);
    }

    public void Export(ConvertedConfig model, ConfigExportOptions options)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(options);

        var settings = model.EvaluateSettings();
        var ordered = settings
            .Where(pair => pair.Value.Length != 0)
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .ToArray();

        string headerText = FormatHeader(ordered);
        ArtifactStaging.WriteIfChanged(options.HeaderPath, headerText);

        if (!string.IsNullOrWhiteSpace(options.ResolvedConfigPath))
        {
            string resolvedText = FormatResolvedConfig(ordered);
            ArtifactStaging.WriteIfChanged(options.ResolvedConfigPath, resolvedText);
        }

        NativeLibWorkspace? workspace = ResolveWorkspaceForExport(model, options);
        if (workspace != null)
        {
            string cmakePath = Path.Combine(workspace.WorkspaceDirectory, "csconfig.cmake");
            string nuttxCompatHeader = Path.Combine(workspace.WorkspaceDirectory, "include", "nuttx", "config.h");
            try
            {
                var boardManifest = workspace.LoadBoardManifest();
                string cmakeContent = FormatCmake(model, workspace, boardManifest);
                ArtifactStaging.WriteIfChanged(cmakePath, cmakeContent);

                if (workspace.HasKernelModule)
                {
                    ArtifactStaging.WriteIfChanged(
                        nuttxCompatHeader,
                        "#pragma once\n#include <ics_lib_config.h>\n");
                    StageNuttXArchHeaders(workspace);
                }
                else
                {
                    WorkspacePublication.TryDeleteFile(nuttxCompatHeader);
                }
            }
            catch
            {
                WorkspacePublication.TryDeleteFile(cmakePath);
                WorkspacePublication.TryDeleteFile(nuttxCompatHeader);
                throw;
            }
        }
    }

    private static void StageNuttXArchHeaders(NativeLibWorkspace workspace)
    {
        var kernelMod = (workspace.Selection.Modules ?? [])
            .FirstOrDefault(NativeLibWorkspace.IsKernelModule);
        if (kernelMod == null || string.IsNullOrWhiteSpace(kernelMod.Root))
            return;

        string armIncludeRoot = Path.Combine(kernelMod.Root, "arch", "arm", "include");
        if (!Directory.Exists(armIncludeRoot))
            return;

        string dstArchDir = Path.Combine(workspace.WorkspaceDirectory, "include", "arch");
        CopyHeaderFilesIfChanged(armIncludeRoot, dstArchDir);

        foreach (string family in new[] { "armv6-m", "armv7-m", "armv8-m" })
        {
            string srcFamily = Path.Combine(armIncludeRoot, family);
            if (Directory.Exists(srcFamily))
                CopyHeaderFilesIfChanged(srcFamily, Path.Combine(dstArchDir, family));
        }
    }

    private static void CopyHeaderFilesIfChanged(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string srcFile in Directory.EnumerateFiles(srcDir, "*.h", SearchOption.TopDirectoryOnly))
        {
            string dstFile = Path.Combine(dstDir, Path.GetFileName(srcFile));
            string content = File.ReadAllText(srcFile);
            ArtifactStaging.WriteIfChanged(dstFile, content);
        }
    }

    private static NativeLibWorkspace? ResolveWorkspaceForExport(ConvertedConfig model, ConfigExportOptions options)
    {
        if (NativeLibWorkspace.TryGetForModel(model, out var attached) && attached != null)
        {
            // Only emit workspace-level csconfig.cmake/nuttx compat header when exporting into that workspace.
            if (NativeLibWorkspace.SamePath(options.HeaderPath, attached.HeaderFile))
                return attached;
        }
        return null;
    }

    private static string FormatHeader(KeyValuePair<string, string>[] ordered)
    {
        var sb = new StringBuilder(ordered.Length * 40 + 256);
        sb.Append("/* ics_lib_config.h -- Autogenerated by CSConfig.NativeLib. Do not edit. */\n\n");
        sb.Append("#ifndef __ICS_LIB_CONFIG_H\n");
        sb.Append("#define __ICS_LIB_CONFIG_H\n\n");

        foreach (var (key, val) in ordered)
        {
            string macro = NativeLibSymbolFormat.Instance.FormatSymbol(key);
            if (val == "y")
                sb.Append("#define ").Append(macro).Append(" 1\n");
            else if (val == "m")
                sb.Append("#define ").Append(macro).Append(" 2\n");
            else if (val == "n")
                sb.Append("#undef ").Append(macro).Append('\n');
            else
                sb.Append("#define ").Append(macro).Append(' ').Append(val).Append('\n');
        }

        sb.Append("\n#endif /* __ICS_LIB_CONFIG_H */\n");
        return sb.ToString();
    }

    private static string FormatResolvedConfig(KeyValuePair<string, string>[] ordered)
    {
        var sb = new StringBuilder(ordered.Length * 36 + 64);
        foreach (var (key, val) in ordered)
        {
            string symbol = NativeLibSymbolFormat.Instance.FormatSymbol(key);
            if (val == "n")
                sb.Append("# ").Append(symbol).Append(" is not set\n");
            else
                sb.Append(symbol).Append('=').Append(val).Append('\n');
        }
        return sb.ToString();
    }

    internal static string FormatCmake(
        ConvertedConfig model,
        NativeLibWorkspace workspace,
        RuntimeBoardManifest? boardManifest)
    {
        var cpuFlags = NativeLibConfigCatalog.ComputeCpuFlags(model, boardManifest);
        var compileOptions = NativeLibConfigCatalog.ComputeCompileOptions(model, cpuFlags);
        var compileDefs = NativeLibConfigCatalog.ComputeCompileDefinitions(model, boardManifest);
        var includeDirs = workspace.CollectIncludeDirectories()
            .Select(p => p.Replace('\\', '/'))
            .ToArray();
        string cStandard = NativeLibConfigCatalog.ComputeCStandard(model);

        var sb = new StringBuilder(512);
        sb.Append("# Generated by CSConfig.NativeLib. Do not edit.\n");
        AppendCmakeList(sb, "ICS_CSCONFIG_CPU_FLAGS", cpuFlags);
        AppendCmakeList(sb, "ICS_CSCONFIG_COMPILE_OPTIONS", compileOptions);
        AppendCmakeList(sb, "ICS_CSCONFIG_COMPILE_DEFINITIONS", compileDefs);
        AppendCmakeList(sb, "ICS_CSCONFIG_INCLUDE_DIRS", includeDirs);
        sb.Append("set(ICS_CSCONFIG_C_STANDARD ").Append(QuoteCmake(cStandard)).Append(")\n");
        return sb.ToString();
    }

    private static void AppendCmakeList(StringBuilder sb, string variableName, IReadOnlyList<string> items)
    {
        sb.Append("set(").Append(variableName);
        foreach (string item in items)
            sb.Append(' ').Append(QuoteCmake(item));
        sb.Append(")\n");
    }

    private static string QuoteCmake(string value)
    {
        var sb = new StringBuilder(value.Length + 2);
        sb.Append('"');
        foreach (char c in value)
        {
            if (c is '\\' or '"' or '$')
                sb.Append('\\');
            sb.Append(c);
        }
        sb.Append('"');
        return sb.ToString();
    }
}
