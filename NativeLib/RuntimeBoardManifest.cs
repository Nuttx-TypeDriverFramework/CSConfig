using System.Text.Json;

namespace CSConfig.NativeLib;

internal sealed record RuntimeBoardManifest(
    string ManifestPath,
    string BoardName,
    string DisplayName,
    IReadOnlyList<string> CpuFlags,
    IReadOnlyList<string> Defines)
{
    public const string FileName = "module.icsmod";
    public const string ExpectedKind = "runtime-board";

    private static readonly JsonDocumentOptions ManifestJsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    public static string? ResolveManifestPath(string? boardSupportPackage)
    {
        if (string.IsNullOrWhiteSpace(boardSupportPackage))
            return null;

        string candidate = Path.Combine(Path.GetFullPath(boardSupportPackage), FileName);
        return File.Exists(candidate) ? candidate : null;
    }

    public static RuntimeBoardManifest? TryLoad(string? boardSupportPackage)
    {
        string? manifestPath = ResolveManifestPath(boardSupportPackage);
        if (manifestPath == null)
            return null;

        return Load(manifestPath);
    }

    public static RuntimeBoardManifest Load(string manifestPath)
    {
        string fullPath = Path.GetFullPath(manifestPath);
        using var doc = JsonDocument.Parse(File.ReadAllBytes(fullPath), ManifestJsonOptions);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException($"Invalid runtime board manifest (expected JSON object): {fullPath}");

        string? kind = TryReadNonEmptyString(root, "kind");
        if (!string.Equals(kind, ExpectedKind, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Invalid runtime board manifest (expected kind '{ExpectedKind}', got '{kind ?? "<missing>"}'): {fullPath}");

        if (!TryGetPropertyIgnoreCase(root, "runtimeBoard", out var runtimeBoard) ||
            runtimeBoard.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException(
                $"Invalid runtime board manifest (missing 'runtimeBoard' object): {fullPath}");
        }

        string? dirName = Path.GetFileName(Path.GetDirectoryName(fullPath));
        string boardName = TryReadNonEmptyString(runtimeBoard, "board")
            ?? TryReadNonEmptyString(root, "id")
            ?? (!string.IsNullOrEmpty(dirName) ? dirName : "board");
        string displayName = TryReadNonEmptyString(root, "displayName") ?? boardName;

        var cpuFlags = new List<string>();
        var defines = new List<string>();

        if (TryGetPropertyIgnoreCase(runtimeBoard, "arch", out var arch) && arch.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(arch, "cpuFlags", out var flagsElem) && flagsElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in flagsElem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } flag)
                    {
                        string trimmed = flag.Trim();
                        if (trimmed.Length > 0)
                            cpuFlags.Add(trimmed);
                    }
                }
            }

            if (TryGetPropertyIgnoreCase(arch, "defines", out var definesElem) && definesElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in definesElem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } def)
                    {
                        string trimmed = def.Trim();
                        if (trimmed.Length > 0)
                            defines.Add(trimmed);
                    }
                }
            }
        }

        return new RuntimeBoardManifest(fullPath, boardName, displayName, cpuFlags, defines);
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
            return true;

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? TryReadNonEmptyString(JsonElement obj, string name)
    {
        if (!TryGetPropertyIgnoreCase(obj, name, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        string? value = prop.GetString()?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }
}
