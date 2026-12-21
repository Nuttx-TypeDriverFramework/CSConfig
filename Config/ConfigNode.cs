namespace CSConfig.Runtime;

public sealed record SelectorInfo(
    string Symbol,
    string Prompt,
    string? TargetSessionKey,
    string Location,
    string? FormattedSymbol = null)
{
    public string NavigationLabel { get; init; } = "";
    public string DisplayText => string.IsNullOrEmpty(Prompt)
        ? (FormattedSymbol ?? Symbol)
        : $"{Prompt} ({FormattedSymbol ?? Symbol})";
}

public sealed class ConfigNode
{
    internal ConfigNode(string kind, string? name, string prompt, string source, int line, ConfigNode? parent)
        => (Kind, Name, Prompt, Source, Line, Parent) = (kind, name, prompt, source, line, parent);
    public string SessionKey { get; internal set; } = "";
    public string? ChoiceKey { get; internal set; }
    public bool IsValueChoice { get; internal set; }
    public ConfigNode? ChoiceGroup => Choice ?? OwnerChoice;
    internal ConfigNode? OwnerChoice;
    public string? OptionOwner { get; internal set; }
    internal List<ConfigNode> Candidates = [];
    public IReadOnlyList<ConfigNode> Options => Candidates.GroupBy(n => n.Name, StringComparer.Ordinal)
        .Select(group => group.FirstOrDefault(n => n.Visible) ?? group.First()).ToArray();
    internal MenuNode? AliasCell;
    public string Kind { get; }
    public string? Name { get; }
    public string Prompt { get; internal set; }
    public string Source { get; internal set; }
    public int Line { get; internal set; }
    public int CsLine { get; internal set; }
    public string Type { get; internal set; } = "";
    public string Help { get; internal set; } = "";
    internal DeclarationBinding? AuthorState;
    internal Action<IItem>? BindAuthor;
    internal Item? GraphItem;
    internal DeclarationState? Scope => ScopeCell?.State.Value as DeclarationState;
    internal MenuNode? ScopeCell;
    public string Value => AliasCell?.State.Value is SymbolState alias ? alias.Value : IsValueChoice ? GraphItem?.Node.Field?.SelectedKey ?? "" :
        GraphItem?.Node.Field?.DisplayValue ?? "";
    public bool IsActive => Active > 0;
    public bool Visible => (Scope?.PromptLimit ?? 0) > 0;
    public bool Editable => Kind is "config" or "menuconfig" && Visible && GraphItem?.Node.Field is { IsReadOnly: false };
    public string Reason { get; internal set; } = "";
    public string ReadOnlyReason { get; internal set; } = "";
    public IReadOnlyList<SelectorInfo> ActiveSelectors { get; internal set; } = [];
    public bool HasOwnCondition => Dependencies.Count > 0 || Visibility.Count > 0;
    public bool IsHardwareSummary { get; internal set; }
    public bool SharesCommentScopeWith(ConfigNode comment)
    {
        if (comment.Parent is not { Kind: "if" } commentIf) return true;
        for (var p = Parent; p != null; p = p.Parent)
            if (ReferenceEquals(p, commentIf)) return true;
        return false;
    }
    public IReadOnlyList<ConfigNode> Children => Items;
    internal List<ConfigNode> Items { get; } = [];
    internal ConfigNode? Parent { get; }
    internal List<Statement> Dependencies { get; } = [];
    internal List<Statement> Defaults { get; } = [];
    internal List<Statement> Implies { get; } = [];
    internal List<Statement> Ranges { get; } = [];
    internal List<Statement> Visibility { get; } = [];
    internal bool Optional, Environment, Computed;
    internal int Active => Scope?.Active ?? 0;
    internal int PromptLimit => Scope?.PromptLimit ?? (Visible ? Parent?.PromptLimit ?? 2 : 0);
    internal ConfigNode? Choice;
}
