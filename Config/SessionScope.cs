using System.Runtime.CompilerServices;

namespace CSConfig.Runtime;

public enum FieldKind { Choice, Integer, Boolean, Computed, Text, Hex, Tristate }
public sealed record Option(string Key, string Label);
public sealed record Field(string Key, string Label, IReadOnlyList<string> Path, FieldKind Kind,
    string DisplayValue, string? SelectedKey, IReadOnlyList<Option> Options, bool IsVisible = true)
{
    public bool IsActive { get; init; } = true;
    public bool IsReadOnly { get; init; }
    public string? UserValue { get; init; }
    public string? RequestedValue { get; init; }
    public IReadOnlyList<string> RequiredBy { get; init; } = [];
}
public sealed record MenuInfo(string Key, string Label, bool IsVisible = true, bool IsActive = true, bool IsReadOnly = false);
public sealed record UpdateInfo(long Sequence, IReadOnlyList<string> Evaluated, IReadOnlyList<string> Changed,
    IReadOnlyList<string> Removed, IReadOnlyList<string> ChangedMenus, TimeSpan Elapsed)
{
    public IReadOnlyList<string> MenuVisibilityChanged { get; init; } = [];
}

internal sealed partial class SessionScope(MenuSession session, MenuNode? owner, string prefix, string top, IReadOnlyList<string> path)
{
    private MenuNode Register(string key, string? label, FieldKind? kind, int line = 0, string source = "")
    {
        if (string.IsNullOrWhiteSpace(key) || key.Contains('/') || key.StartsWith('@'))
            throw new ArgumentException($"Invalid menu key '{key}'.");
        string name = prefix + key;
        var node = new MenuNode(name, prefix.Length == 0 && kind == null ? key : top, owner, kind)
        {
            SourceFile = source, SourceLine = line
        };
        if (prefix.Length == 0 && kind == null) node.TopMenu = new(key, label!);
        session.Register(node);
        return node;
    }

    public SessionMenu Menu(string key, string label, Action<SessionScope> define,
        [CallerLineNumber] int line = 0, [CallerFilePath] string source = "")
    {
        var node = Register(key, label, null, line, source);
        node.Label = label;
        var handle = new SessionMenu(session, node);
        session.InScope(node, () => define(new SessionScope(session, node, node.Key + "/", node.Top, Array.AsReadOnly<string>([.. path, label]))));
        return handle;
    }
}
