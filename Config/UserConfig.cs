using System.Globalization;
using System.Numerics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSConfig.Config;

namespace CSConfig.Runtime;

public sealed partial class ConvertedConfig
{
    public const string ProductArchiveKind = "product";
    public const string BaselineArchiveKind = "baseline";
    public const string DiagnosticSnapshotFileName = "config-snapshot.json";

    public sealed record RuleReason(string Location, string[] Inputs);

    public sealed record SnapshotSymbol(
        string Type,
        string EffectiveValue,
        string Origin,
        string? UserValue = null,
        bool Emitted = true,
        RuleReason[]? Reasons = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record BaselineFile(
        [property: JsonPropertyOrder(-1)] string Kind,
        SortedDictionary<string, JsonElement> Values,
        SortedDictionary<string, string>? Choices = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ProductFile(
        [property: JsonPropertyOrder(-2)] string Kind,
        [property: JsonPropertyOrder(-1)] ProjectIdentity? Project,
        SortedDictionary<string, JsonElement> Values,
        SortedDictionary<string, string>? Choices = null);

    public sealed record DiagnosticSnapshotFile(
        ProjectIdentity? Project,
        SortedDictionary<string, SnapshotSymbol> Symbols);

    [JsonSerializable(typeof(string))]
    [JsonSerializable(typeof(BaselineFile))]
    [JsonSerializable(typeof(ProductFile))]
    [JsonSerializable(typeof(DiagnosticSnapshotFile))]
    [JsonSourceGenerationOptions(
        PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
    private partial class UserJson : JsonSerializerContext { }

    private static readonly UserJson FormattedUserJson = new(new JsonSerializerOptions
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    });

    private static readonly JsonElement JsonTrue = JsonDocument.Parse("true").RootElement.Clone();
    private static readonly JsonElement JsonFalse = JsonDocument.Parse("false").RootElement.Clone();

    public static void ValidateUserFilePath(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".csconfig", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("User configuration files must use the .csconfig extension.");
    }

    private string SymbolType(string name) =>
        symbols.TryGetValue(name, out var defs)
            ? defs.FirstOrDefault(d => d.Type.Length != 0)?.Type ?? ""
            : "";

    private static JsonElement EncodeJsonValue(string type, string decodedValue) => type switch
    {
        "bool" => decodedValue == "y" ? JsonTrue : JsonFalse,
        "tristate" => decodedValue switch
        {
            "y" => JsonTrue,
            "n" => JsonFalse,
            "m" => JsonSerializer.SerializeToElement("m", FormattedUserJson.String),
            _ => throw new InvalidDataException($"Invalid tristate value: {decodedValue}")
        },
        "int" => EncodeJsonInteger(decodedValue),
        "hex" => JsonSerializer.SerializeToElement(
            decodedValue.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? decodedValue : "0x" + decodedValue,
            FormattedUserJson.String),
        _ => JsonSerializer.SerializeToElement(decodedValue, FormattedUserJson.String)
    };

    private static JsonElement EncodeJsonInteger(string decodedValue)
    {
        if (!BigInteger.TryParse(decodedValue, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            throw new InvalidDataException($"Invalid integer value: {decodedValue}");
        using var doc = JsonDocument.Parse(value.ToString(CultureInfo.InvariantCulture));
        return doc.RootElement.Clone();
    }

    internal static bool TryReadIntegerText(JsonElement element, out string integerText)
    {
        integerText = "";
        if (element.ValueKind != JsonValueKind.Number)
            return false;
        string raw = element.GetRawText();
        if (raw.IndexOfAny(['.', 'e', 'E']) >= 0)
            return false;
        if (!BigInteger.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value))
            return false;
        integerText = value.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    internal static bool TryDecodeJsonValue(
        string nodeType,
        JsonElement element,
        out string internalValue,
        out string actualKindName)
    {
        internalValue = "";
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                actualKindName = "bool";
                if (nodeType is "bool" or "tristate")
                {
                    internalValue = "y";
                    return true;
                }
                return false;

            case JsonValueKind.False:
                actualKindName = "bool";
                if (nodeType is "bool" or "tristate")
                {
                    internalValue = "n";
                    return true;
                }
                return false;

            case JsonValueKind.Number:
                actualKindName = TryReadIntegerText(element, out string intText) ? "int" : "number";
                if (nodeType == "int" && actualKindName == "int")
                {
                    internalValue = intText;
                    return true;
                }
                return false;

            case JsonValueKind.String:
                string text = element.GetString()!;
                bool looksHex = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && RuleContext.Numeric(text, out _);
                actualKindName = looksHex ? "hex" : "string";
                if (nodeType == "tristate")
                {
                    if (text == "m")
                    {
                        internalValue = "m";
                        return true;
                    }
                    return false;
                }
                if (nodeType == "hex")
                {
                    if (looksHex)
                    {
                        internalValue = text;
                        return true;
                    }
                    return false;
                }
                if (nodeType is "string" or "choice")
                {
                    internalValue = text;
                    return true;
                }
                return false;

            default:
                actualKindName = element.ValueKind.ToString().ToLowerInvariant();
                return false;
        }
    }

    private static string DecodeUntypedJsonValue(JsonElement element, out string rawSetting)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                rawSetting = "y";
                return "y";
            case JsonValueKind.False:
                rawSetting = "n";
                return "n";
            case JsonValueKind.Number when TryReadIntegerText(element, out string intText):
                rawSetting = intText;
                return intText;
            case JsonValueKind.String:
                string text = element.GetString()!;
                rawSetting = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && RuleContext.Numeric(text, out _)
                    ? text
                    : "\"" + Escape(text) + "\"";
                return text;
            default:
                throw new InvalidDataException($"Unsupported JSON value kind: {element.ValueKind}");
        }
    }

    public static string FormatJsonValueForDisplay(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => element.GetRawText(),
        JsonValueKind.String => element.GetString()!,
        _ => element.GetRawText()
    };

    private static bool AreSameLogicalChoice(ConfigNode[] groups)
    {
        if (groups.Length <= 1)
            return true;
        var first = groups[0];
        var members = first.Options.Select(n => n.Name).ToHashSet(StringComparer.Ordinal);
        return groups.Skip(1).All(c =>
            c.Source == first.Source &&
            c.CsLine == first.CsLine &&
            c.ChoiceKey == first.ChoiceKey &&
            members.SetEquals(c.Options.Select(n => n.Name)));
    }

    private ConfigNode[] ResolveSymbolChoiceGroups(string symbolName, out bool ambiguous)
    {
        ambiguous = false;
        if (!symbols.TryGetValue(symbolName, out var defs))
            return [];
        var groups = defs.Select(n => n.Choice).OfType<ConfigNode>().Distinct().ToArray();
        if (groups.Length > 1 && !AreSameLogicalChoice(groups))
            ambiguous = true;
        return groups;
    }

    private bool NeedsChoiceDisambiguation(ConfigNode choice, string selectedMember)
    {
        if (!symbols.TryGetValue(selectedMember, out _))
            return true;
        ResolveSymbolChoiceGroups(selectedMember, out bool ambiguous);
        return ambiguous;
    }

    public void SaveUserConfig(string path)
    {
        ValidateUserFilePath(path);
        var topValues = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        var topChoices = new SortedDictionary<string, string>(StringComparer.Ordinal);

        foreach (var (name, value) in explicitUserSelections)
        {
            var node = Find(name);
            if (node.Choice is { } group && value == "y")
            {
                if (NeedsChoiceDisambiguation(group, name))
                {
                    string groupKey = group.ChoiceKey ?? group.Name
                        ?? throw new InvalidDataException($"Ambiguous choice for {SymbolFormat.FormatSymbol(name)} has no stable key.");
                    topChoices[groupKey] = SymbolFormat.FormatSymbol(name);
                    continue;
                }
                topValues[SymbolFormat.FormatSymbol(name)] = JsonTrue;
                continue;
            }
            string type = SymbolType(name);
            topValues[SymbolFormat.FormatSymbol(name)] = EncodeJsonValue(type, value);
        }

        var file = new ProductFile(
            ProductArchiveKind,
            ProjectIdentity,
            topValues,
            topChoices.Count > 0 ? topChoices : null);
        WriteIfChangedAtomically(path, JsonSerializer.Serialize(file, FormattedUserJson.ProductFile) + "\n");
    }

    public DiagnosticSnapshotFile BuildDiagnosticSnapshot()
    {
        var rows = new SortedDictionary<string, SnapshotSymbol>(StringComparer.Ordinal);
        var namesByCell = values.ToDictionary(pair => pair.Value, pair => pair.Key);
        var published = ResolvedSettings(Settings());
        foreach (string name in symbols.Keys.Union(published.Keys))
        {
            explicitUserSelections.TryGetValue(name, out string? userVal);
            bool emitted = published.TryGetValue(name, out var literal) && literal.Length > 0;
            var state = symbols.ContainsKey(name) ? EffectiveSymbol(name) : null;
            string effective = emitted ? DecodeValue(literal!) : state!.Value;
            var node = state == null ? null : Find(name);
            bool isIdentity = SymbolFormat.IdentitySymbol != null && name == SymbolFormat.IdentitySymbol;
            string type = isIdentity ? "string" : node?.Type is { Length: > 0 } declared ? declared : "external";
            string origin = isIdentity ? "identity" : state?.Origin ?? "baseline";
            if (origin == "choice" && userVal != null && userVal == effective) origin = "user";
            var reasons = SnapshotReasons(name, namesByCell);
            if (HardwareFacts != null &&
                !(HardwareFacts.Requirements.TryGetValue(name, out var hwReq) && !hwReq.Required) &&
                HardwareFacts.GetRequirementSources(name) is { Count: > 0 } sources)
            {
                origin = "rule";
                reasons = [.. reasons ?? [], .. sources.Select(source => new RuleReason(source, []))];
            }
            rows.Add(SymbolFormat.FormatSymbol(name), new(type, effective, origin, userVal, emitted, reasons));
        }
        return new DiagnosticSnapshotFile(ProjectIdentity, rows);
    }

    public void SaveDiagnosticSnapshot(string path)
    {
        var snapshot = BuildDiagnosticSnapshot();
        WriteIfChangedAtomically(path, JsonSerializer.Serialize(snapshot, FormattedUserJson.DiagnosticSnapshotFile) + "\n");
    }

    public static DiagnosticSnapshotFile ReadDiagnosticSnapshot(string path, ISymbolFormat? format = null)
    {
        format ??= DefaultSymbolFormat.Instance;
        const string expected = "Expected a JSON diagnostic snapshot file.";
        DiagnosticSnapshotFile file;
        try
        {
            using var stream = File.OpenRead(path);
            file = JsonSerializer.Deserialize(stream, FormattedUserJson.DiagnosticSnapshotFile)
                ?? throw new InvalidDataException(expected);
        }
        catch (JsonException ex) { throw new InvalidDataException(expected, ex); }
        if (file.Symbols == null)
            throw new InvalidDataException(expected);
        file.Project?.Validate();
        foreach (var (key, row) in file.Symbols)
        {
            if (!format.HasPrefix(key) || format.StripPrefix(key).Length == 0 || row == null ||
                string.IsNullOrEmpty(row.Type) || string.IsNullOrEmpty(row.Origin) || row.EffectiveValue == null ||
                row.Reasons?.Any(reason => reason == null || string.IsNullOrWhiteSpace(reason.Location) ||
                    reason.Inputs == null || reason.Inputs.Any(string.IsNullOrEmpty)) == true)
                throw new InvalidDataException($"Incomplete diagnostic snapshot symbol {key}.");
        }
        return file;
    }

    public BaselineFile BuildBaseline(
        Func<IReadOnlyDictionary<string, JsonElement>?, IReadOnlyDictionary<string, string>?, ConvertedConfig> createReferenceModel,
        IReadOnlySet<string>? excludedSymbols = null)
    {
        ArgumentNullException.ThrowIfNull(createReferenceModel);
        var targetSettings = EvaluateSettings();
        string? idSym = SymbolFormat.IdentitySymbol;

        bool IsExcluded(string name) =>
            (idSym != null && name == idSym) ||
            (excludedSymbols?.Contains(name) == true) ||
            IsHardwareLockedSymbol(name, out _);

        var candidateValues = new Dictionary<string, string>(StringComparer.Ordinal);
        var candidateChoices = new Dictionary<string, string>(StringComparer.Ordinal);

        void RecordChoiceSelection(ConfigNode choice, string selectedMember)
        {
            if (NeedsChoiceDisambiguation(choice, selectedMember) && !string.IsNullOrEmpty(choice.ChoiceKey))
            {
                candidateChoices[choice.ChoiceKey] = SymbolFormat.FormatSymbol(selectedMember);
            }
            else
            {
                candidateValues[selectedMember] = "y";
            }
        }

        Dictionary<string, JsonElement> EncodeCandidates()
        {
            var encoded = new Dictionary<string, JsonElement>(candidateValues.Count, StringComparer.Ordinal);
            foreach (var (name, val) in candidateValues)
                encoded[name] = EncodeJsonValue(SymbolType(name), val);
            return encoded;
        }

        // Pass 1: Contextual minimal diff directly from current evaluated model.
        foreach (var choice in choices)
        {
            if (IsHardwareLockedChoice(choice)) continue;
            string? actual = ReadChoice(choice);
            if (actual == null || IsExcluded(actual)) continue;
            string? defaultMember = ComputeContextualDefaultChoice(choice);
            if (actual == defaultMember) continue;
            RecordChoiceSelection(choice, actual);
        }

        foreach (string name in symbols.Keys)
        {
            if (IsExcluded(name)) continue;
            var defs = symbols[name];
            if (defs.Any(d => d.Computed)) continue;
            int visible = 0;
            ConfigNode? group = null;
            foreach (var node in defs)
            {
                var scope = ReadScope(node);
                visible = Math.Max(visible, scope.PromptLimit);
                if (scope.PromptLimit > 0 && node.Choice != null) group = node.Choice;
            }
            if (group != null || visible == 0) continue;
            var actualState = EffectiveSymbol(name);
            if (!actualState.Emitted) continue;
            if (actualState.Origin is "rule" or "computed") continue;
            var (defValue, defEmitted) = ComputeContextualDefault(name);
            if (defEmitted && Equivalent(name, FormatRawSetting(name, actualState.Value), FormatRawSetting(name, defValue)))
                continue;
            candidateValues[name] = actualState.Value;
        }

        // Pass 2: Iterative fixed-point refinement against pure reference model.
        for (int iteration = 0; iteration < 16; iteration++)
        {
            var refModel = createReferenceModel(EncodeCandidates(), candidateChoices.Count > 0 ? candidateChoices : null);
            var refSettings = refModel.EvaluateSettings();
            var diffs = targetSettings.Keys.Union(refSettings.Keys)
                .Where(n => !IsExcluded(n) && !Equivalent(n, targetSettings.GetValueOrDefault(n, "n"), refSettings.GetValueOrDefault(n, "n")))
                .Order(StringComparer.Ordinal)
                .ToArray();
            if (diffs.Length == 0)
                break;

            bool addedAny = false;
            foreach (string name in diffs)
            {
                if (!symbols.TryGetValue(name, out var defs)) continue;
                var choiceGroups = defs.Select(d => d.Choice).OfType<ConfigNode>().Distinct().ToArray();
                if (choiceGroups.Length > 0)
                {
                    foreach (var group in choiceGroups)
                    {
                        if (IsHardwareLockedChoice(group)) continue;
                        string? actual = ReadChoice(group);
                        if (actual == null || IsExcluded(actual)) continue;
                        int beforeValCount = candidateValues.Count;
                        int beforeChoiceCount = candidateChoices.Count;
                        RecordChoiceSelection(group, actual);
                        if (candidateValues.Count != beforeValCount || candidateChoices.Count != beforeChoiceCount)
                            addedAny = true;
                    }
                    continue;
                }

                if (defs.Any(d => d.Computed)) continue;
                var node = Find(name);
                if (!node.Visible) continue;
                var state = EffectiveSymbol(name);
                if (state.Origin is "rule" or "computed") continue;
                string targetVal = targetSettings.TryGetValue(name, out var raw) && raw.Length > 0
                    ? DecodeValue(raw)
                    : state.Value;
                if (!candidateValues.TryGetValue(name, out var existing) || existing != targetVal)
                {
                    candidateValues[name] = targetVal;
                    addedAny = true;
                }
            }
            if (!addedAny)
                break;
        }

        // Pass 3: Format, serialize/deserialize roundtrip, and verify exact evaluation equivalence.
        var formattedValues = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, value) in candidateValues)
        {
            if (IsExcluded(name)) continue;
            formattedValues.Add(SymbolFormat.FormatSymbol(name), EncodeJsonValue(SymbolType(name), value));
        }
        var formattedChoices = candidateChoices.Count > 0
            ? new SortedDictionary<string, string>(candidateChoices, StringComparer.Ordinal)
            : null;

        var file = new BaselineFile(
            BaselineArchiveKind,
            formattedValues,
            formattedChoices);

        string json = JsonSerializer.Serialize(file, FormattedUserJson.BaselineFile) + "\n";
        var parsed = ParseBaselineJson(json, SymbolFormat);
        var verifyValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in parsed.Values)
            verifyValues.Add(SymbolFormat.StripPrefix(key), value);

        var verifyModel = createReferenceModel(verifyValues, parsed.Choices);
        var verifySettings = verifyModel.EvaluateSettings();
        var verifyDiffs = targetSettings.Keys.Union(verifySettings.Keys)
            .Where(n => (idSym == null || n != idSym) &&
                        (excludedSymbols == null || !excludedSymbols.Contains(n)) &&
                        !Equivalent(n, targetSettings.GetValueOrDefault(n, "n"), verifySettings.GetValueOrDefault(n, "n")))
            .Order(StringComparer.Ordinal)
            .ToArray();
        if (verifyDiffs.Length > 0)
        {
            var examples = verifyDiffs.Take(10)
                .Select(n => $"{SymbolFormat.FormatSymbol(n)}: expected {targetSettings.GetValueOrDefault(n, "n")}, got {verifySettings.GetValueOrDefault(n, "n")}");
            throw new InvalidDataException($"Saved baseline failed roundtrip verification ({verifyDiffs.Length} differences). " + string.Join(", ", examples));
        }

        return file;
    }

    public void SaveBaseline(
        string path,
        Func<IReadOnlyDictionary<string, JsonElement>?, IReadOnlyDictionary<string, string>?, ConvertedConfig> createReferenceModel,
        IReadOnlySet<string>? excludedSymbols = null)
    {
        ValidateUserFilePath(path);
        var file = BuildBaseline(createReferenceModel, excludedSymbols);
        WriteIfChangedAtomically(path, JsonSerializer.Serialize(file, FormattedUserJson.BaselineFile) + "\n");
    }

    RuleReason[]? SnapshotReasons(string target, Dictionary<MenuNode, string> namesByCell)
    {
        var reasons = new List<RuleReason>();
        if (floors.TryGetValue(target, out var rules))
            foreach (var (cell, source, rule) in rules)
            {
                if (((Dictionary<string, int>)cell.State.Value!).GetValueOrDefault(target) <= 0) continue;
                var inputs = new SortedSet<string>(StringComparer.Ordinal);
                var visited = new HashSet<MenuNode>();
                void ReadInputs(MenuNode node)
                {
                    if (!visited.Add(node)) return;
                    foreach (var input in node.Inputs)
                        if (namesByCell.TryGetValue(input, out string? name)) inputs.Add(SymbolFormat.FormatSymbol(name));
                        else if (input.State.Value is DeclarationState) ReadInputs(input);
                }
                ReadInputs(cell);
                reasons.Add(new(Location(source, rule), inputs.ToArray()));
            }
        return reasons.Count == 0 ? null : reasons.OrderBy(reason => reason.Location, StringComparer.Ordinal)
            .ThenBy(reason => string.Join(",", reason.Inputs), StringComparer.Ordinal).ToArray();
    }

    public static bool WriteIfChangedAtomically(string path, string contents)
    {
        string target = Path.GetFullPath(path);
        byte[] bytes = new System.Text.UTF8Encoding(false).GetBytes(contents);
        if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
            return false;
        if (Path.GetDirectoryName(target) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
        string temporary = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, target, true);
            return true;
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public static BaselineFile ReadBaselineFile(string path, ISymbolFormat? format = null)
    {
        format ??= DefaultSymbolFormat.Instance;
        ValidateUserFilePath(path);
        return ParseBaselineJson(File.ReadAllText(path), format);
    }

    private static BaselineFile ParseBaselineJson(string json, ISymbolFormat format)
    {
        const string expected = "Expected a JSON .csconfig baseline file.";
        BaselineFile file;
        try
        {
            file = JsonSerializer.Deserialize(json, FormattedUserJson.BaselineFile) ?? throw new InvalidDataException(expected);
        }
        catch (JsonException ex) { throw new InvalidDataException(expected, ex); }
        if (!string.Equals(file.Kind, BaselineArchiveKind, StringComparison.Ordinal) ||
            file.Values == null)
            throw new InvalidDataException(expected);

        ValidateFormattedJsonValues(file.Values, format);
        ValidateFormattedChoices(file.Choices, format);
        return file;
    }

    public static ProductFile ReadProductFile(string path, ISymbolFormat? format = null)
    {
        format ??= DefaultSymbolFormat.Instance;
        ValidateUserFilePath(path);
        const string expected = "Expected a JSON .csconfig product file.";
        ProductFile file;
        try
        {
            using var stream = File.OpenRead(path);
            file = JsonSerializer.Deserialize(stream, FormattedUserJson.ProductFile) ?? throw new InvalidDataException(expected);
        }
        catch (JsonException ex) { throw new InvalidDataException(expected, ex); }
        if (!string.Equals(file.Kind, ProductArchiveKind, StringComparison.Ordinal) ||
            file.Values == null)
            throw new InvalidDataException(expected);
        file.Project?.Validate();
        ValidateFormattedJsonValues(file.Values, format);
        ValidateFormattedChoices(file.Choices, format);
        return file;
    }

    private static void ValidateFormattedJsonValues(IDictionary<string, JsonElement> map, ISymbolFormat format)
    {
        foreach (var (key, value) in map)
        {
            if (!format.HasPrefix(key) || format.StripPrefix(key).Length == 0)
                throw new InvalidDataException($"Invalid .csconfig value key {key}.");
            bool validKind = value.ValueKind is JsonValueKind.True or JsonValueKind.False or JsonValueKind.String ||
                             (value.ValueKind == JsonValueKind.Number && TryReadIntegerText(value, out _));
            if (!validKind)
                throw new InvalidDataException($"Invalid JSON value for .csconfig entry {key}.");
        }
    }

    private static void ValidateFormattedChoices(IDictionary<string, string>? map, ISymbolFormat format)
    {
        if (map == null) return;
        foreach (var (groupKey, selected) in map)
        {
            if (string.IsNullOrWhiteSpace(groupKey) ||
                string.IsNullOrEmpty(selected) ||
                !format.HasPrefix(selected) || format.StripPrefix(selected).Length == 0)
                throw new InvalidDataException($"Invalid .csconfig choice entry {groupKey}.");
        }
    }

    private bool restoring;

    public IReadOnlyList<string> LoadUserConfig(string path)
    {
        var file = ReadProductFile(path, SymbolFormat);
        ValidateProjectIdentity(file.Project);

        var before = new Dictionary<string, string>(requested);
        var beforeAssigned = new Dictionary<string, string>(assigned);
        var beforePicked = new Dictionary<ConfigNode, string>(picked);
        var beforeExplicit = new Dictionary<string, string>(explicitUserSelections);
        restoring = true;
        try
        {
            var warnings = new List<string>();
            RunGraphEdit(ResetUserSelections, loading: true);
            if (Session.Feedback.Length > 0) warnings.Add(Session.Feedback);

            var pending = new Dictionary<string, string>(StringComparer.Ordinal);
            var restoredChoices = new Dictionary<ConfigNode, (ConfigNode[] Mounts, string Option)>();

            foreach (var (key, element) in file.Values)
            {
                string name = SymbolFormat.StripPrefix(key);
                if (!symbols.ContainsKey(name))
                {
                    warnings.Add($"{SymbolFormat.FormatSymbol(name)} is no longer declared; skipped.");
                    continue;
                }
                var node = Find(name);
                string type = SymbolType(name);
                if (!TryDecodeJsonValue(type, element, out string decoded, out string actualKind))
                {
                    warnings.Add($"{SymbolFormat.FormatSymbol(name)} changed type from {actualKind} to {type}; skipped.");
                    continue;
                }
                if (decoded == "y")
                {
                    var mounts = ResolveSymbolChoiceGroups(name, out bool ambiguous);
                    if (ambiguous)
                        throw new InvalidDataException($"{SymbolFormat.FormatSymbol(name)} maps to multiple choices. Select a member explicitly.");
                    if (mounts.Length > 0)
                    {
                        var group = mounts[0];
                        if (!restoredChoices.TryAdd(group, (mounts, name)))
                            throw new InvalidDataException($"Duplicate selection for choice {group.ChoiceKey ?? group.Name ?? name}.");
                        pending[name] = "y";
                        continue;
                    }
                }
                try { pending[name] = Normalize(node, decoded); }
                catch (ArgumentException ex) { warnings.Add($"{SymbolFormat.FormatSymbol(name)}: {ex.Message}"); }
            }

            if (file.Choices != null)
            {
                foreach (var (groupKey, formattedOption) in file.Choices)
                {
                    string option = SymbolFormat.StripPrefix(formattedOption);
                    var mounts = FindSavedChoices(groupKey, option, groupEntry: true);
                    if (mounts.Length == 0)
                        mounts = FindSavedChoices(groupKey, option, groupEntry: false);
                    if (mounts.Length == 0)
                    {
                        warnings.Add($"Choice {groupKey} for {SymbolFormat.FormatSymbol(option)} is no longer declared; skipped.");
                        continue;
                    }
                    var group = mounts[0];
                    if (!restoredChoices.TryAdd(group, (mounts, option)))
                        throw new InvalidDataException($"Duplicate selection for choice {groupKey}.");
                    if (symbols.TryGetValue(option, out var defs) && defs.Any(n => n.Choice == group))
                        pending[option] = "y";
                }
            }

            RestoreApplicable(pending, warnings);
            foreach (var (mounts, option) in restoredChoices.Values)
            {
                var group = mounts.FirstOrDefault(m => m.Visible) ?? mounts[0];
                var replacement = ReadChoice(group);
                if (replacement == option) continue;
                if (!group.Visible)
                {
                    if (InDormantOption(group) && picked.GetValueOrDefault(group) == option) continue;
                    warnings.Add($"Choice {group.ChoiceKey ?? group.Name} is inactive; its default will apply when enabled in place of {SymbolFormat.FormatSymbol(option)}.");
                    continue;
                }
                if (replacement == null)
                {
                    var available = group.IsValueChoice ? group.Options : all.Where(n => n.Choice == group);
                    replacement = available.FirstOrDefault(n => n.Visible)?.Name;
                    if (replacement == null)
                        throw new InvalidDataException($"Choice {group.Name ?? group.ChoiceKey ?? option} has no available member to replace {SymbolFormat.FormatSymbol(option)}.");
                    SetValues(new Dictionary<string, string> { [replacement] = "y" });
                    explicitUserSelections.Remove(replacement);
                }
                warnings.Add($"Choice member {SymbolFormat.FormatSymbol(option)} is unavailable; selected {SymbolFormat.FormatSymbol(replacement)}.");
            }
            restoring = false;
            Session.Committed();
            return warnings;
        }
        catch
        {
            RunGraphEdit(() =>
            {
                var names = DifferentKeys(requested, before).Union(DifferentKeys(explicitUserSelections, beforeExplicit))
                    .Union(DifferentKeys(assigned, beforeAssigned)).ToArray();
                var groups = DifferentKeys(picked, beforePicked).ToArray();
                assigned.Clear();
                foreach (var pair in beforeAssigned) assigned.Add(pair.Key, pair.Value);
                requested.Clear();
                foreach (var pair in before) requested.Add(pair.Key, pair.Value);
                picked.Clear();
                foreach (var pair in beforePicked) picked.Add(pair.Key, pair.Value);
                explicitUserSelections.Clear();
                foreach (var pair in beforeExplicit) explicitUserSelections.Add(pair.Key, pair.Value);
                DirtySelections(names, groups);
            }, loading: true);
            throw;
        }
        finally { restoring = false; }
    }

    private ConfigNode[] FindSavedChoices(string? key, string option, bool groupEntry)
    {
        var matches = key == null ? [] : choices.Where(c => groupEntry ? c.ChoiceKey == key : c.Name == key).ToArray();
        if (matches.Length == 0 && groupEntry && key != null)
            matches = choices.Where(c => c.Name == key).ToArray();
        if (matches.Length > 1 && symbols.TryGetValue(option, out var declarations))
        {
            var exact = matches.Where(c => declarations.Any(n => n.Choice == c)).ToArray();
            if (exact.Length != 0) matches = exact;
        }
        if (matches.Length > 1 && !AreSameLogicalChoice(matches))
            throw new InvalidDataException($"{SymbolFormat.FormatSymbol(option)} maps to multiple choices. Select a member explicitly.");
        return matches;
    }

    private static IEnumerable<TKey> DifferentKeys<TKey>(Dictionary<TKey, string> current, Dictionary<TKey, string> previous)
        where TKey : notnull => current.Keys.Union(previous.Keys).Where(key =>
            current.GetValueOrDefault(key) != previous.GetValueOrDefault(key));

    private void RestoreApplicable(Dictionary<string, string> pending, List<string> warnings)
    {
        void Apply(Dictionary<string, string> additions)
        {
            var combined = new Dictionary<string, string>(explicitUserSelections);
            foreach (var pair in additions) combined[pair.Key] = pair.Value;
            SetValues(combined);
        }
        while (pending.Count > 0)
        {
            // Related edits can require one another, so try the complete set before isolating conflicts.
            try { Apply(pending); return; }
            catch (Exception ex) when (IsRejectedInput(ex)) { }
            int previous = pending.Count;
            var rejected = new List<string>();
            foreach (var (name, value) in pending.ToArray())
            {
                try
                {
                    Apply(new Dictionary<string, string> { [name] = value });
                    pending.Remove(name);
                }
                catch (Exception ex) when (IsRejectedInput(ex)) { rejected.Add($"{SymbolFormat.FormatSymbol(name)}={value} skipped: {ex.Message}"); }
            }
            if (previous == pending.Count)
            {
                // Two mutually constrained edits may only succeed together while a third is obsolete.
                foreach (var excluded in pending.Keys.ToArray())
                {
                    if (pending.Count < 3) break;
                    var rest = new Dictionary<string, string>(pending);
                    rest.Remove(excluded);
                    try { Apply(rest); }
                    catch (Exception ex) when (IsRejectedInput(ex)) { continue; }
                    foreach (var accepted in rest.Keys) pending.Remove(accepted);
                    break;
                }
                if (previous == pending.Count) { warnings.AddRange(rejected); return; }
            }
        }
    }

    private static bool IsRejectedInput(Exception error) => error is ArgumentException or FormatException or OverflowException;
}
