using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CSConfig.Runtime;

public sealed partial class ConvertedConfig
{
    readonly Dictionary<string, string> external = new(StringComparer.Ordinal), externalRaw = new(StringComparer.Ordinal);
    string identity = "csconfig/converted";
    readonly Dictionary<string, string> baseline = new(StringComparer.Ordinal);
    bool baselineValuesAreDecoded;
    public IReadOnlyList<ConfigNode> UnreachableDeclarations { get; private set; } = [];

    public static Dictionary<string, string> ReadSelections(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            string value = property.Value.ValueKind switch
            {
                JsonValueKind.True => "y",
                JsonValueKind.False => "n",
                JsonValueKind.Number when TryReadIntegerText(property.Value, out string intText) => intText,
                JsonValueKind.String => property.Value.GetString()!,
                _ => throw new FormatException($"Expected one scalar value per setting: {property.Name}")
            };
            if (!entries.TryAdd(property.Name, value))
                throw new FormatException($"Duplicate setting: {property.Name}");
        }
        return entries;
    }

    void ReadUnreachable()
    {
        var catalog = new List<ConfigNode>();
        foreach (string path in UnreachableSources)
        {
            ConfigNode? current = null;
            var groups = new Stack<ConfigNode?>();
            foreach (var s in ReadDeclarations(path))
            {
                if (s.Keyword == "choice")
                {
                    current = s.ChoiceKey == null ? null : new ConfigNode("choice", s.Text, "", path, s.Line, null)
                        { ChoiceKey = s.ChoiceKey, IsValueChoice = true, Reason = "Not sourced by this profile", CsLine = s.CsLine };
                    groups.Push(current);
                    if (current != null) catalog.Add(current);
                }
                else if (s.Keyword == "endchoice") { groups.Pop(); current = null; }
                else if (s.Keyword == "candidate" && groups.TryPeek(out var group) && group != null)
                {
                    current = new ConfigNode("candidate", s.Text, "", path, s.Line, group)
                        { Choice = group, Reason = group.Reason, CsLine = s.CsLine };
                    group.Candidates.Add(current);
                }
                else if (s.Keyword is "config" or "menuconfig")
                {
                    current = new ConfigNode(s.Keyword, s.Text, "", path, s.Line, null) { Reason = "Not sourced by this profile", CsLine = s.CsLine };
                    catalog.Add(current);
                }
                else if (s.Keyword is "if" or "menu" or "choice" or "comment" or "include" or "mount" or "endif" or "endmenu" or "endchoice")
                    current = null;
                else if (current != null)
                {
                    if (s.Keyword is "bool" or "boolean" or "tristate" or "int" or "hex" or "string" or "prompt")
                    {
                        if (s.Keyword != "prompt") current.Type = s.Keyword;
                        if (s.Text != null)
                        {
                            current.Prompt = s.Text;
                            if (current.Kind == "choice" && current.ChoiceKey is { Length: 0 })
                                current.ChoiceKey = !string.IsNullOrEmpty(current.Name) ? current.Name : $"{path}:{s.Text}";
                        }
                    }
                    else if (s.Keyword == "help") current.Help = s.Text!;
                }
            }
        }
        UnreachableDeclarations = catalog;
    }

    static string DecodeValue(string raw) => raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"'
        ? Regex.Replace(raw[1..^1], @"\\(.)", "$1") : raw;

    internal bool IsHardwareLockedChoice(ConfigNode choice) =>
        HardwareLockedChoiceCandidate(choice) != null || IsSupersededHardwareChoice(choice);

    internal bool IsHardwareLockedSymbol(string name, out string reason)
    {
        if (HardwareFacts != null)
        {
            if (HardwareFacts.Symbols.TryGetValue(name, out var sym))
            {
                reason = string.IsNullOrWhiteSpace(sym.Source) ? "hardware fact" : sym.Source;
                return true;
            }
            if (HardwareFacts.Requirements.TryGetValue(name, out var req) && req.Required)
            {
                reason = req.Reason ?? "hardware requirement";
                return true;
            }
            if (symbols.TryGetValue(name, out var defs) && defs.Any(d => d.Choice is { } c && IsHardwareLockedChoice(c)))
            {
                reason = "hardware-locked choice";
                return true;
            }
        }
        reason = "";
        return false;
    }

    string FormatRawSetting(string name, string decodedValue) =>
        symbols.TryGetValue(name, out var defs) && defs.Any(n => n.Type is "string" or "choice")
            ? "\"" + Escape(decodedValue) + "\""
            : decodedValue;

    void ApplyBaseline(
        IReadOnlyDictionary<string, string>? baselineSettings,
        IReadOnlyDictionary<string, string>? baselineRawSettings,
        IReadOnlyDictionary<string, JsonElement>? baselineJsonValues = null,
        IReadOnlyDictionary<string, string>? baselineChoices = null,
        bool valuesAreDecoded = false,
        bool enforceHardwareLocks = false)
    {
        baselineValuesAreDecoded = valuesAreDecoded || baselineJsonValues != null;

        if (HardwareFacts != null && enforceHardwareLocks)
        {
            if (baselineSettings != null)
            {
                foreach (string name in baselineSettings.Keys)
                {
                    if (IsHardwareLockedSymbol(name, out string lockReason))
                        throw new InvalidDataException($"Baseline cannot override hardware-locked symbol {SymbolFormat.FormatSymbol(name)} ({lockReason}).");
                }
            }

            if (baselineJsonValues != null)
            {
                foreach (string name in baselineJsonValues.Keys)
                {
                    if (IsHardwareLockedSymbol(name, out string lockReason))
                        throw new InvalidDataException($"Baseline cannot override hardware-locked symbol {SymbolFormat.FormatSymbol(name)} ({lockReason}).");
                }
            }

            if (baselineChoices != null)
            {
                foreach (var (groupKey, formattedOption) in baselineChoices)
                {
                    string option = SymbolFormat.StripPrefix(formattedOption);
                    if (IsHardwareLockedSymbol(option, out string optReason))
                        throw new InvalidDataException($"Baseline choice '{groupKey}' cannot override hardware-locked symbol {SymbolFormat.FormatSymbol(option)} ({optReason}).");
                    var mounts = FindSavedChoices(groupKey, option, groupEntry: true);
                    if (mounts.Length == 0)
                        mounts = FindSavedChoices(groupKey, option, groupEntry: false);
                    if (mounts.Any(IsHardwareLockedChoice))
                        throw new InvalidDataException($"Baseline cannot override hardware-locked choice '{groupKey}'.");
                }
            }
        }

        if (baselineSettings != null)
        {
            if (!valuesAreDecoded)
            {
                foreach (var (name, raw) in baselineRawSettings ?? baselineSettings)
                    baseline[name] = raw;
            }

            foreach (var (name, val) in baselineSettings)
            {
                string raw = valuesAreDecoded
                    ? FormatRawSetting(name, val)
                    : (baselineRawSettings != null && baselineRawSettings.TryGetValue(name, out var r) ? r : val);
                string value = valuesAreDecoded || baselineRawSettings != null ? val : DecodeValue(raw);
                if (valuesAreDecoded)
                    baseline[name] = raw;
                if (SymbolFormat.IdentitySymbol != null && name == SymbolFormat.IdentitySymbol && value.Length != 0)
                    identity = value;
                if (!symbols.TryGetValue(name, out var defs))
                {
                    external[name] = value;
                    externalRaw[name] = raw;
                    continue;
                }
                requested[name] = value;
                if (value == "y")
                    foreach (var n in defs)
                        if (n.Choice != null) picked[n.Choice] = name;
            }
        }

        if (baselineJsonValues != null)
        {
            foreach (var (name, element) in baselineJsonValues)
            {
                if (!symbols.TryGetValue(name, out var defs))
                {
                    string extVal = DecodeUntypedJsonValue(element, out string extRaw);
                    baseline[name] = extRaw;
                    if (SymbolFormat.IdentitySymbol != null && name == SymbolFormat.IdentitySymbol && extVal.Length != 0)
                        identity = extVal;
                    external[name] = extVal;
                    externalRaw[name] = extRaw;
                    continue;
                }
                string type = SymbolType(name);
                if (!TryDecodeJsonValue(type, element, out string value, out string actualKind))
                    throw new InvalidDataException($"Baseline symbol {SymbolFormat.FormatSymbol(name)} expects {type}, got {actualKind}.");
                string raw = FormatRawSetting(name, value);
                baseline[name] = raw;
                if (SymbolFormat.IdentitySymbol != null && name == SymbolFormat.IdentitySymbol && value.Length != 0)
                    identity = value;
                requested[name] = value;
                if (value == "y")
                {
                    var distinctGroups = ResolveSymbolChoiceGroups(name, out bool ambiguous);
                    if (ambiguous)
                        throw new InvalidDataException($"{SymbolFormat.FormatSymbol(name)} maps to multiple choices. Specify it under \"choices\".");
                    foreach (var group in distinctGroups)
                        picked[group] = name;
                }
            }
        }

        if (baselineChoices != null)
        {
            foreach (var (groupKey, formattedOption) in baselineChoices)
            {
                string option = SymbolFormat.StripPrefix(formattedOption);
                var mounts = FindSavedChoices(groupKey, option, groupEntry: true);
                if (mounts.Length == 0)
                    mounts = FindSavedChoices(groupKey, option, groupEntry: false);
                if (mounts.Length == 0)
                    throw new InvalidDataException($"Baseline choice '{groupKey}' for {SymbolFormat.FormatSymbol(option)} is not declared.");
                foreach (var group in mounts)
                    picked[group] = option;
                if (symbols.ContainsKey(option))
                {
                    requested[option] = "y";
                    baseline[option] = "y";
                }
            }
        }

        if (profileIdentity != null && SymbolFormat.IdentitySymbol != null)
            requested[SymbolFormat.IdentitySymbol] = profileIdentity;
        if (external.Count > 0)
            diagnostics.Add($"{external.Count} external baseline symbols are carried through without C# declarations.");
    }

    internal (string Value, bool Emitted) ComputeContextualDefault(string name)
    {
        var previous = RuleContext.Active;
        RuleContext.Active = context;
        try
        {
            var definitions = symbols[name];
            string type = definitions.FirstOrDefault(node => node.Type.Length != 0)?.Type ?? "";
            bool flag = type is "bool" or "tristate";
            int visible = 0, active = 0;
            foreach (var node in definitions)
            {
                var scope = ReadScope(node);
                visible = Math.Max(visible, scope.PromptLimit);
                active = Math.Max(active, scope.Active);
            }

            bool emitted = !definitions.Any(node => node.Environment);
            string value = flag ? "n" : "";
            int limit = 0;
            foreach (var node in definitions)
            {
                int scope = ReadScope(node).Active;
                if (scope == 0) continue;
                foreach (var rule in node.Defaults)
                {
                    limit = Math.Min(scope, Condition(rule));
                    if (limit == 0) continue;
                    value = rule.Value!(context);
                    break;
                }
                if (limit > 0) break;
            }

            if (flag)
            {
                int rank = Math.Min(RuleContext.Rank(value), limit);
                if (active > 0)
                {
                    int hint = Math.Min(active, ReadFloor(name, implied: true));
                    if (hint > rank) rank = hint;
                }
                int floor = ReadFloor(name, implied: false);
                rank = Math.Max(rank, floor);
                value = RuleContext.Tri(rank == 1 && (type == "bool" || !Modules) ? 2 : rank);
            }
            else if (type is "int" or "hex")
            {
                foreach (var node in definitions)
                {
                    if (ReadScope(node).Active == 0) continue;
                    var range = node.Ranges.FirstOrDefault(rule => Condition(rule) > 0);
                    if (range == null) continue;
                    string lower = range.Value!(context), upper = range.Upper!(context);
                    if (RuleContext.Compare(value, lower) < 0) value = lower;
                    if (RuleContext.Compare(value, upper) > 0) value = upper;
                    break;
                }
            }
            return (value, emitted && (visible > 0 || limit > 0 || flag && value != "n"));
        }
        finally
        {
            RuleContext.Active = previous;
        }
    }

    internal string? ComputeContextualDefaultChoice(ConfigNode choice)
    {
        var previous = RuleContext.Active;
        RuleContext.Active = context;
        try
        {
            if (ReadScope(choice).PromptLimit == 0) return null;
            if (HardwareLockedChoiceCandidate(choice) is { } hwSelected) return hwSelected;
            if (choice.Optional) return null;
            var members = choice.Candidates;
            bool Available(string? name) =>
                name != null && members.Any(member => member.Name == name && ReadScope(member).PromptLimit > 0);
            foreach (var rule in choice.Defaults)
                if (Condition(rule) > 0 && (rule.CandidateSymbol?.Invoke() ?? rule.Text) is { } key && Available(key))
                    return key;
            return members.FirstOrDefault(member => ReadScope(member).PromptLimit > 0)?.Name;
        }
        finally
        {
            RuleContext.Active = previous;
        }
    }

    Dictionary<string, string> Settings()
    {
        var settings = new Dictionary<string, string>(externalRaw, StringComparer.Ordinal);
        foreach (var name in symbols.Keys)
        {
            var result = EffectiveSymbol(name);
            if (!result.Emitted) continue;
            string value = result.Value;
            if (symbols[name].Any(n => n.Type is "string" or "choice")) value = "\"" + Escape(value) + "\"";
            settings[name] = value;
        }
        return settings;
    }

    void CheckBaseline()
    {
        var actual = Settings();
        var expectedKeys = profileIdentity == null && !baselineValuesAreDecoded ? baseline.Keys.Union(actual.Keys) : baseline.Keys;
        string? idSym = SymbolFormat.IdentitySymbol;
        var differences = expectedKeys
            .Where(n => (idSym == null || n != idSym)
                && !(HardwareFacts != null && symbols.ContainsKey(n) && EffectiveSymbol(n).Origin is "computed" or "rule" or "inactive")
                && !Equivalent(n, actual.GetValueOrDefault(n, "n"), baseline.GetValueOrDefault(n, "n")))
            .ToArray();
        if (differences.Length == 0) return;
        var examples = differences.Take(5)
            .Select(n => $"{SymbolFormat.FormatSymbol(n)}: {baseline.GetValueOrDefault(n, "n")} -> {actual.GetValueOrDefault(n, "n")}");
        throw new InvalidDataException($"Current C# profile cannot reproduce this baseline ({differences.Length} differences). " + string.Join(", ", examples));
    }

    bool Equivalent(string name, string a, string b) => a == b ||
        symbols.TryGetValue(name, out var defs) && defs.Any(n => n.Type is "hex" or "int")
        && RuleContext.Numeric(a, out var av) && RuleContext.Numeric(b, out var bv) && av == bv;

    Dictionary<string, string> ResolvedSettings(Dictionary<string, string> settings)
    {
        if (SymbolFormat.IdentitySymbol is not { } idSym)
            return settings;

        bool changed = baseline.Count > 0 && settings.Keys.Union(baseline.Keys).Any(n =>
            n != idSym && !Equivalent(n, settings.GetValueOrDefault(n, "n"), baseline.GetValueOrDefault(n, "n")));
        string board = profileIdentity ?? (symbols.ContainsKey(idSym) ? ReadSymbol(idSym) : identity);
        if (board.Length == 0) board = identity;
        if (changed && !board.EndsWith("-dirty", StringComparison.Ordinal)) board += "-dirty";
        settings[idSym] = "\"" + Escape(board) + "\"";
        return settings;
    }

    public void ExportHeader(string path)
    {
        var settings = ResolvedSettings(Settings());
        var sb = new StringBuilder(settings.Count * 36 + 128);
        sb.Append("/* Auto-generated configuration header. Do not edit. */\n\n");
        sb.Append("#ifndef CSCONFIG_EXPORTED_H\n");
        sb.Append("#define CSCONFIG_EXPORTED_H\n\n");
        foreach (var (key, val) in settings.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (val.Length == 0) continue;
            string macro = SymbolFormat.FormatSymbol(key);
            if (val == "y")
                sb.Append("#define ").Append(macro).Append(" 1\n");
            else if (val == "m")
                sb.Append("#define ").Append(macro).Append(" 2\n");
            else if (val == "n")
                sb.Append("#undef ").Append(macro).Append('\n');
            else
                sb.Append("#define ").Append(macro).Append(' ').Append(val).Append('\n');
        }
        sb.Append("\n#endif /* CSCONFIG_EXPORTED_H */\n");
        WriteIfChangedAtomically(path, sb.ToString());
    }

    public IReadOnlyDictionary<string, string> EvaluateSettings() => ResolvedSettings(Settings());

    public bool AreValuesEquivalent(string symbolName, string a, string b) => Equivalent(symbolName, a, b);

    public string ReadSymbolValue(string name) => ReadSymbol(name);

    public bool TryGetSymbolState(string name, out string value, out bool emitted, out string origin)
    {
        if (!symbols.ContainsKey(name))
        {
            value = "";
            emitted = false;
            origin = "";
            return false;
        }
        var state = EffectiveSymbol(name);
        value = state.Value;
        emitted = state.Emitted;
        origin = state.Origin;
        return true;
    }

    public bool HasSymbol(string name) => symbols.ContainsKey(name);

    public bool HasBaseline => baseline.Count > 0;

    public IReadOnlyDictionary<string, string> BaselineValues => baseline;

    public string DefaultIdentity => identity;

    public void CaptureDefaultsAsBaseline()
    {
        baseline.Clear();
        foreach (var pair in Settings())
            baseline.Add(pair.Key, pair.Value);
    }

    static string Escape(string text) => text.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
