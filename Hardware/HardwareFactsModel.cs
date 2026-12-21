using CSConfig.Config;

namespace CSConfig.Hardware;

public sealed class HardwareFactsModel : IHardwareFacts
{
    public string Identity { get; init; } = "";
    public string Fingerprint { get; init; } = "";
    public string SourceLabel { get; init; } = "";

    public IReadOnlyDictionary<string, HardwareSymbolFact> Symbols { get; init; } =
        new Dictionary<string, HardwareSymbolFact>(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, HardwareRequirementFact> Requirements { get; init; } =
        new Dictionary<string, HardwareRequirementFact>(StringComparer.Ordinal);

    public IReadOnlyList<string> SupersededChoicePrefixes { get; init; } = [];
    public HardwareViewSummary? ViewSummary { get; init; }

    public Func<string, bool>? ModuleFilter { get; init; }

    public bool ShouldIncludeModule(string logicalSource)
    {
        ArgumentNullException.ThrowIfNull(logicalSource);
        return ModuleFilter?.Invoke(logicalSource) ?? true;
    }

    public IReadOnlyList<string> GetRequirementSources(string symbol)
    {
        ArgumentNullException.ThrowIfNull(symbol);
        return Requirements.TryGetValue(symbol, out var requirement) && requirement.Required
            ? requirement.Sources
            : [];
    }
}
