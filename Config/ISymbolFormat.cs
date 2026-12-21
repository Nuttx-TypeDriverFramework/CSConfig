namespace CSConfig.Config;

public interface ISymbolFormat
{
    string Prefix { get; }
    string? IdentitySymbol { get; }
    string SymbolDisplayLabel { get; }

    string FormatSymbol(string rawName);
    string StripPrefix(string name);
    bool HasPrefix(string name);
}

public sealed class DefaultSymbolFormat : ISymbolFormat
{
    public static DefaultSymbolFormat Instance { get; } = new();

    public string Prefix => "";
    public string? IdentitySymbol => null;
    public string SymbolDisplayLabel => "符号名";

    public string FormatSymbol(string rawName) => rawName;
    public string StripPrefix(string name) => name;
    public bool HasPrefix(string name) => !string.IsNullOrEmpty(name);
}
