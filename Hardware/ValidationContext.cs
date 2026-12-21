namespace CSConfig.Hardware;

public enum DiagnosticSeverity
{
    Error,
    Warning
}

public sealed record ValidationDiagnostic(
    DiagnosticSeverity Severity,
    SourceRef Source,
    string Category,
    string Description)
{
    public string Format() => $"{Source.File}:{Source.Member} {Category}: {Description}";
    public override string ToString() => Format();
}

public sealed class ValidationContext
{
    private readonly List<ValidationDiagnostic> diagnostics = [];
    private readonly Dictionary<ResourceKey, (SourceRef Source, string? Owner)> claims = new();
    private readonly Dictionary<ResourceKey, (string Value, SourceRef Source, string? Owner)> consistentValues = new();

    public IReadOnlyList<ValidationDiagnostic> Diagnostics => diagnostics;
    public IReadOnlyList<ValidationDiagnostic> Errors =>
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
    public IReadOnlyList<ValidationDiagnostic> Warnings =>
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Warning).ToArray();
    public bool HasErrors => diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    public void Error(SourceRef source, string category, string description)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        diagnostics.Add(new ValidationDiagnostic(
            DiagnosticSeverity.Error,
            source,
            NormalizeCategory(category),
            description));
    }

    public void Warning(SourceRef source, string category, string description)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        diagnostics.Add(new ValidationDiagnostic(
            DiagnosticSeverity.Warning,
            source,
            NormalizeCategory(category),
            description));
    }

    public bool Check(bool condition, SourceRef source, string category, string description)
    {
        if (!condition)
            Error(source, category, description);
        return condition;
    }

    public bool Claim(
        ResourceKey key,
        SourceRef source,
        string? ownerLabel = null,
        string conflictCategory = "OSCFG_CONFLICT")
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(source);

        if (claims.TryAdd(key, (source, ownerLabel)))
            return true;

        var existing = claims[key];
        string currentOwner = FormatOwner(source, ownerLabel);
        string previousOwner = FormatOwner(existing.Source, existing.Owner);
        Error(source, conflictCategory,
            $"Resource ({key.Domain}, {key.Key}) claimed by {currentOwner} conflicts with {previousOwner}.");
        return false;
    }

    public bool ClaimAll(
        IEnumerable<ResourceKey> keys,
        SourceRef source,
        string? ownerLabel = null,
        string conflictCategory = "OSCFG_CONFLICT")
    {
        ArgumentNullException.ThrowIfNull(keys);
        bool allSucceeded = true;
        foreach (var key in keys)
        {
            if (!Claim(key, source, ownerLabel, conflictCategory))
                allSucceeded = false;
        }
        return allSucceeded;
    }

    public bool CheckConsistentValue(
        ResourceKey key,
        string value,
        SourceRef source,
        string? ownerLabel = null,
        string conflictCategory = "OSCFG_CONFLICT",
        string? conflictDescription = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(source);

        if (consistentValues.TryAdd(key, (value, source, ownerLabel)))
            return true;

        var existing = consistentValues[key];
        if (string.Equals(existing.Value, value, StringComparison.Ordinal))
            return true;

        string currentOwner = FormatOwner(source, ownerLabel);
        string previousOwner = FormatOwner(existing.Source, existing.Owner);
        Error(source, conflictCategory,
            conflictDescription ??
            $"Shared resource ({key.Domain}, {key.Key}) value '{value}' set by {currentOwner} conflicts with '{existing.Value}' set by {previousOwner}.");
        return false;
    }

    public bool TrySeedClaim(ResourceKey key, SourceRef source, string? ownerLabel = null)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(source);
        return claims.TryAdd(key, (source, ownerLabel));
    }

    public void ImportClaimsFrom(ValidationContext source)
    {
        ArgumentNullException.ThrowIfNull(source);
        foreach (var (key, entry) in source.claims)
            claims.TryAdd(key, entry);
        foreach (var (key, entry) in source.consistentValues)
            consistentValues.TryAdd(key, entry);
    }

    public void ThrowIfErrors()
    {
        var errors = Errors;
        if (errors.Count > 0)
            throw new InvalidDataException(string.Join(Environment.NewLine, errors.Select(e => e.Format())));
    }

    private static string NormalizeCategory(string category)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        return category.StartsWith("OSCFG_", StringComparison.Ordinal)
            ? category
            : "OSCFG_" + category;
    }

    private static string FormatOwner(SourceRef source, string? ownerLabel) =>
        string.IsNullOrWhiteSpace(ownerLabel)
            ? $"{source.File}:{source.Member}"
            : $"{ownerLabel} ({source.File}:{source.Member})";
}
