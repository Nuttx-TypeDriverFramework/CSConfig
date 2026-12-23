using CSConfig.Config;

namespace CSConfig.NativeLib;

public sealed class NativeLibSymbolFormat : ISymbolFormat
{
    public static NativeLibSymbolFormat Instance { get; } = new();

    public string Prefix => "CONFIG_";
    public string? IdentitySymbol => null;
    public string SymbolDisplayLabel => "CONFIG_ 符号";

    public string FormatSymbol(string rawName) =>
        rawName.StartsWith("CONFIG_", StringComparison.Ordinal) ? rawName : "CONFIG_" + rawName;

    public string StripPrefix(string name) =>
        name.StartsWith("CONFIG_", StringComparison.Ordinal) ? name[7..] : name;

    public bool HasPrefix(string name) =>
        name.StartsWith("CONFIG_", StringComparison.Ordinal) && name.Length > 7;
}
