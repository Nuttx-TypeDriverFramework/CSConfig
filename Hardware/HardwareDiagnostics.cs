using System.Reflection;
using System.Text.RegularExpressions;

namespace CSConfig.Hardware;

public static class HardwareDiagnostics
{
    private static readonly Regex FormattedDiagRegex = new(
        @"^(?<file>(?:[A-Za-z]:)?[^:\r\n]+):(?<member>[^:\s]+)\s+(?<cat>OSCFG_[A-Z0-9_]+):\s*(?<desc>.+)$",
        RegexOptions.CultureInvariant);
    private static readonly Regex LeadingOscfgRegex = new(
        @"^(?<cat>OSCFG_[A-Z0-9_]+):\s*(?<desc>.*)$",
        RegexOptions.CultureInvariant);
    private static readonly Regex CanonicalCategoryRegex = new(
        @"^OSCFG_[A-Z0-9_]+$",
        RegexOptions.CultureInvariant);

    public static string StripOscfgPrefix(string message)
    {
        string current = message.TrimStart();
        while (true)
        {
            var m = LeadingOscfgRegex.Match(current);
            if (!m.Success)
                break;
            current = m.Groups["desc"].Value.TrimStart();
        }
        return current;
    }

    public static string NormalizeDiagnosticCategory(string? rawCategory, string defaultCategory = "OSCFG_TOPOLOGY")
    {
        if (!string.IsNullOrWhiteSpace(rawCategory))
        {
            string trimmed = rawCategory.Trim();
            if (CanonicalCategoryRegex.IsMatch(trimmed))
                return trimmed;
        }
        return defaultCategory;
    }

    public static void NormalizeDiagnosticException(
        Exception ex,
        SourceRef fallbackSource,
        string? sourceRootDirectory,
        ValidationContext ctx,
        string defaultCategory = "OSCFG_TOPOLOGY")
    {
        ArgumentNullException.ThrowIfNull(ex);
        ArgumentNullException.ThrowIfNull(fallbackSource);
        ArgumentNullException.ThrowIfNull(ctx);

        Exception unwrapped = ex;
        while (unwrapped is TargetInvocationException or TypeInitializationException && unwrapped.InnerException is not null)
            unwrapped = unwrapped.InnerException;

        string fallbackCat = unwrapped is KeyNotFoundException ? "OSCFG_TOPOLOGY" : defaultCategory;
        SourceRef normFallback = fallbackSource.Normalize(sourceRootDirectory);
        string raw = unwrapped.Message ?? unwrapped.GetType().Name;
        string[] lines = raw.Split(["\r\n", "\n"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
        {
            ctx.Error(normFallback, fallbackCat, unwrapped.GetType().Name);
            return;
        }

        foreach (string line in lines)
        {
            var formatted = FormattedDiagRegex.Match(line);
            if (formatted.Success)
            {
                var src = new SourceRef(formatted.Groups["file"].Value, formatted.Groups["member"].Value)
                    .Normalize(sourceRootDirectory);
                string cleanDesc = StripOscfgPrefix(formatted.Groups["desc"].Value);
                string cat = NormalizeDiagnosticCategory(formatted.Groups["cat"].Value, fallbackCat);
                ctx.Error(src, cat, string.IsNullOrWhiteSpace(cleanDesc) ? line : cleanDesc);
                continue;
            }

            var oscfgOnly = LeadingOscfgRegex.Match(line);
            if (oscfgOnly.Success)
            {
                string cleanDesc = StripOscfgPrefix(oscfgOnly.Groups["desc"].Value);
                string cat = NormalizeDiagnosticCategory(oscfgOnly.Groups["cat"].Value, fallbackCat);
                ctx.Error(normFallback, cat, string.IsNullOrWhiteSpace(cleanDesc) ? line : cleanDesc);
                continue;
            }

            ctx.Error(normFallback, fallbackCat, line);
        }
    }

    public static string FormatExceptionDiagnostic(
        Exception ex,
        SourceRef fallbackSource,
        string? sourceRootDirectory,
        string defaultCategory = "OSCFG_TOPOLOGY")
    {
        var ctx = new ValidationContext();
        NormalizeDiagnosticException(ex, fallbackSource, sourceRootDirectory, ctx, defaultCategory);
        return string.Join(Environment.NewLine, ctx.Errors.Select(e => e.Format()));
    }

    public static void ForwardNormalizedDiagnostics(
        ValidationContext source,
        ValidationContext target,
        string? sourceRootDirectory,
        string defaultCategory = "OSCFG_TOPOLOGY")
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        foreach (var diag in source.Diagnostics)
        {
            SourceRef normSrc = diag.Source.Normalize(sourceRootDirectory);
            string cleanDesc = StripOscfgPrefix(diag.Description);
            string cat = NormalizeDiagnosticCategory(diag.Category, defaultCategory);
            if (diag.Severity == DiagnosticSeverity.Error)
                target.Error(normSrc, cat, cleanDesc);
            else
                target.Warning(normSrc, cat, cleanDesc);
        }
    }

    public static void ThrowNormalizedIfErrors(ValidationContext ctx, string? sourceRootDirectory)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var errors = ctx.Errors;
        if (errors.Count == 0)
            return;

        var formatted = new List<string>(errors.Count);
        foreach (var err in errors)
        {
            SourceRef normSrc = err.Source.Normalize(sourceRootDirectory);
            string cleanDesc = StripOscfgPrefix(err.Description);
            string cat = NormalizeDiagnosticCategory(err.Category);
            formatted.Add($"{normSrc.File}:{normSrc.Member} {cat}: {cleanDesc}");
        }
        throw new InvalidDataException(string.Join(Environment.NewLine, formatted));
    }

    public static bool IsValidAliasName(string? alias) =>
        !string.IsNullOrEmpty(alias) && alias.All(static c => c is >= '!' and <= '~' and not '/');
}
