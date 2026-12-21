namespace CSConfig.Runtime;

public sealed partial class ConvertedConfig
{
    readonly List<(ConfigNode? Scope, string Source, Statement Rule)> effects = [];
    readonly List<(ConfigNode? Scope, string Source, Statement Rule)> constraints = [];
    readonly Dictionary<string, string> assigned = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> requested = new(StringComparer.Ordinal);
    readonly Dictionary<ConfigNode, string> picked = [];
    internal readonly Dictionary<string, string> explicitUserSelections = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> initialRequested = new(StringComparer.Ordinal);
    readonly Dictionary<ConfigNode, string> initialPicked = [];

    internal void ResetUserSelections()
    {
        var names = explicitUserSelections.Keys.Concat(assigned.Keys).ToArray();
        foreach (string key in assigned.Keys.ToArray()) Write(assigned, key, null);
        var changedGroups = picked.Keys.Concat(initialPicked.Keys).Where(k => picked.GetValueOrDefault(k) != initialPicked.GetValueOrDefault(k)).ToArray();
        requested.Clear();
        foreach (var (name, value) in initialRequested) requested.Add(name, value);
        picked.Clear();
        foreach (var (choice, member) in initialPicked) picked.Add(choice, member);
        explicitUserSelections.Clear();
        DirtySelections(names, changedGroups);
    }

    int Condition(Statement s) => s.Condition == null ? 2 : RuleContext.Rank(s.Condition(context));
    public bool ModulesEnabled => Modules;
    bool Modules => moduleSymbol != null && context.Symbol(moduleSymbol) == "y";

    public ConfigNode Find(string name)
    {
        name = SymbolFormat.StripPrefix(name);
        if (!symbols.TryGetValue(name, out var declarations)) throw new KeyNotFoundException(name);
        return declarations.FirstOrDefault(n => n.Editable) ?? declarations.FirstOrDefault(n => n.Visible) ?? declarations[0];
    }

    public void SetValue(ConfigNode node, string value)
    {
        if (node.IsValueChoice)
        {
            if (node.Scope?.Locked == true || HardwareLockedChoiceCandidate(node) != null)
                throw new ArgumentException("Choice is read-only.");
            var member = node.Options.FirstOrDefault(n => n.Visible && n.Name == value)
                ?? throw new ArgumentException($"Unknown choice option {value}.");
            PickOption(node, member);
            return;
        }
        if (node.Kind == "candidate" && value == "y" && node.Visible)
        {
            if (node.Choice!.Scope?.Locked == true || HardwareLockedChoiceCandidate(node.Choice!) != null)
                throw new ArgumentException("Choice is read-only.");
            PickOption(node.Choice!, node);
            return;
        }
        if (!node.Editable || node.Name == null)
            throw new ArgumentException(node.Reason.Length > 0 ? node.Reason : "Setting is read-only.");
        SetValues(new Dictionary<string, string> { [node.Name] = value });
    }

    void PickOption(ConfigNode choice, ConfigNode member)
    {
        if (choice.Scope?.Locked == true || HardwareLockedChoiceCandidate(choice) != null)
            throw new ArgumentException("Choice is read-only.");
        if (!Session.Editing) { SetValues(new Dictionary<string, string> { [member.Name!] = "y" }); return; }
        if (ReadChoice(choice) == member.Name) return;
        Write(picked, choice, member.Name);
        Session.DirtyRule(choiceCells[choice]);
    }

    public void SetValues(IReadOnlyDictionary<string, string> selections)
    {
        var normalized = new Dictionary<string, string>();
        RunGraphEdit(() =>
        {
            foreach (var (name, raw) in selections)
            {
                var n = Find(name);
                var defs = symbols[n.Name!];
                if (HardwareFacts?.Symbols.ContainsKey(n.Name!) == true)
                    throw new ArgumentException("Derived from hardware device tree: " + name);
                if (HardwareFacts?.Requirements.TryGetValue(n.Name!, out var hwReq) == true && hwReq.Required)
                    throw new ArgumentException("Required by hardware device tree: " + name);
                if (defs.Any(d => d.Computed)) throw new ArgumentException("Calculated from other settings: " + name);
                var typed = defs.FirstOrDefault(d => d.Type.Length != 0) ?? n;
                string value = Normalize(typed, raw);
                normalized.Add(n.Name!, value);
                Write(assigned, n.Name!, null);
                Write(requested, n.Name!, value);
                Write(explicitUserSelections, n.Name!, value);
                foreach (var d in defs)
                {
                    if (d.Choice is not { } group) continue;
                    if (HardwareLockedChoiceCandidate(group) != null)
                        throw new ArgumentException("Selected by hardware device tree: " + name);
                    var old = picked.GetValueOrDefault(group);
                    if (value == "y")
                    {
                        if (old != null && old != n.Name && !selections.ContainsKey(old))
                        {
                            Write(explicitUserSelections, old, null);
                            DirtySelections([old], []);
                        }
                        Write(picked, group, n.Name);
                    }
                    else if (old == n.Name) Write(picked, group, null);
                    Session.DirtyRule(choiceCells[group]);
                }
                DirtySelections([n.Name!], []);
            }
        }, validate: () =>
        {
            foreach (var (name, value) in normalized)
            {
                var n = Find(name);
                if (restoring && !n.Visible && InDormantOption(n)) continue;
                if (restoring && n.Visible && EffectiveSymbol(name).Origin == "rule" &&
                    !(HardwareFacts?.Requirements.TryGetValue(name, out var req) == true && req.Required))
                    continue;
                if (!n.Visible || value != n.Value)
                    throw new ArgumentException($"Cannot apply {name}={value} ({n.Reason}; effective value {n.Value})");
            }
        });
    }

    static bool InDormantOption(ConfigNode n)
    {
        for (ConfigNode? node = n; node != null; node = node.Parent)
            if (node.IsValueChoice && !node.Visible || node.AuthorState is { Active: false } or { Visible: false } ||
                node.OwnerChoice is { IsValueChoice: true } group && group.Value != node.OptionOwner) return true;
        return false;
    }

    void Write<TKey>(Dictionary<TKey, string> dictionary, TKey key, string? value) where TKey : notnull
    {
        bool present = dictionary.TryGetValue(key, out var before);
        if (before == value) return;
        Session.OnRollback(() => { if (present) dictionary[key] = before!; else dictionary.Remove(key); });
        if (value == null) dictionary.Remove(key); else dictionary[key] = value;
    }

    void AssignFromEvent(ConfigNode node, string value)
    {
        if (!node.Editable || node.Name == null) throw new InvalidOperationException($"Read-only setting {node.Prompt}.");
        string normalized = Normalize(node, value);
        if (node.Value == normalized) return;
        Write(assigned, node.Name, normalized);
        DirtySelections([node.Name], []);
    }

    static string Normalize(ConfigNode node, string value)
    {
        if (value.IndexOfAny(['\0', '\r', '\n']) >= 0) throw new ArgumentException("Enter a single line.");
        bool valid = node.Type switch
        {
            "bool" => value is "y" or "n",
            "tristate" => value is "y" or "n" or "m",
            "int" => !value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && RuleContext.Numeric(value, out _),
            "hex" => RuleContext.Numeric(value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? value : "0x" + value, out _),
            "string" or "choice" => true,
            _ => false
        };
        if (!valid) throw new ArgumentException($"Invalid {node.Type} value for {node.Name}: {value}");
        return node.Type == "hex" && !value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? "0x" + value : value;
    }
}
