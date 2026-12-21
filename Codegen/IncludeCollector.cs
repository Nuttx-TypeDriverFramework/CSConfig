using System.Text;
using CSConfig.Hardware;

namespace CSConfig.Codegen;

public sealed class IncludeCollector
{
    private readonly HashSet<string> angleIncludes = new(StringComparer.Ordinal);
    private readonly HashSet<string> quoteIncludes = new(StringComparer.Ordinal);

    public void Add(string? header)
    {
        if (string.IsNullOrWhiteSpace(header))
            return;

        string trimmed = header.Trim();
        if (trimmed.IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new InvalidDataException($"Invalid include path '{header}': control characters are not allowed.");

        if (trimmed.StartsWith('<') || trimmed.EndsWith('>'))
        {
            if (!(trimmed.StartsWith('<') && trimmed.EndsWith('>') && trimmed.Length >= 3) ||
                trimmed.IndexOf('<', 1) >= 0 ||
                trimmed.IndexOf('>', 0, trimmed.Length - 1) >= 0 ||
                trimmed.Contains('"'))
            {
                throw new InvalidDataException($"Malformed angle include path '{header}'.");
            }

            angleIncludes.Add(trimmed);
            return;
        }

        if (trimmed.StartsWith('"') || trimmed.EndsWith('"'))
        {
            if (!(trimmed.StartsWith('"') && trimmed.EndsWith('"') && trimmed.Length >= 3) ||
                trimmed.IndexOf('"', 1, trimmed.Length - 2) >= 0)
            {
                throw new InvalidDataException($"Malformed quoted include path '{header}'.");
            }

            quoteIncludes.Add(trimmed);
            return;
        }

        quoteIncludes.Add($"\"{trimmed}\"");
    }

    public void Add(CType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        Add(type.Header);
    }

    public void Add(CIdent ident)
    {
        ArgumentNullException.ThrowIfNull(ident);
        Add(ident.Header);
    }

    public void Add(CValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        switch (value)
        {
            case CInt i:
                Add("<stdint.h>");
                if (i.Kind == CIntKind.Size)
                    Add("<stddef.h>");
                break;

            case CBytes b:
                Add("<stdint.h>");
                if (b.Data.Length == 0)
                    Add("<stddef.h>");
                break;

            case CBool:
                Add("<stdbool.h>");
                break;

            case CNull:
                Add("<stddef.h>");
                break;

            case CIdent id:
                Add(id.Header);
                break;

            case CStruct st:
                Add(st.Type);
                foreach (var field in st.Fields)
                    Add(field.Value);
                break;

            case CArray arr:
                Add(arr.Element);
                foreach (var item in arr.Items)
                    Add(item);
                break;

            case CStr:
            case CRefNode:
            case CRefProvider:
            case CRefStorage:
                break;

            default:
                throw new InvalidDataException($"Unsupported CValue subtype '{value.GetType().Name}'.");
        }
    }

    public void Add(FamilyRef family, bool includeStorageHeader = false)
    {
        ArgumentNullException.ThrowIfNull(family);
        Add(family.PublicHeader);
        Add(family.FamilyConfigType);
        if (includeStorageHeader)
        {
            Add(family.StorageHeader);
            Add(family.DeviceType);
        }
    }

    public void Add(DriverRef driver, bool includeStorageHeader = false)
    {
        ArgumentNullException.ThrowIfNull(driver);
        Add(driver.Header);
        Add(driver.ConfigType);
        Add(driver.Family, includeStorageHeader);
    }

    public void Add(IProviderNode provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        Add(provider.Header);
        Add(provider.ConfigType);
    }

    public void Add(IDeviceNode device, bool includeStorageHeader = false)
    {
        ArgumentNullException.ThrowIfNull(device);
        Add(device.Driver, includeStorageHeader);
        Add(device.HwConfig);
        Add(device.FamilyConfig);
        foreach (var resource in device.Resources)
        {
            Add(resource.Provider);
            Add(resource.Config);
        }
    }

    public IReadOnlyList<string> GetOrderedHeaders()
    {
        var result = new List<string>(angleIncludes.Count + quoteIncludes.Count);
        result.AddRange(angleIncludes.OrderBy(h => h, StringComparer.Ordinal));
        result.AddRange(quoteIncludes.OrderBy(h => h, StringComparer.Ordinal));
        return result;
    }

    public string FormatDirectives() => FormatDirectives(tierClassifier: null);

    public string FormatDirectives(Func<string, int>? tierClassifier)
    {
        if (angleIncludes.Count == 0 && quoteIncludes.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        if (tierClassifier is null)
        {
            foreach (string header in GetOrderedHeaders())
            {
                sb.Append("#include ");
                sb.Append(header);
                sb.Append('\n');
            }
            return sb.ToString();
        }

        var entries = new List<(int Tier, int QuoteRank, string Header)>(angleIncludes.Count + quoteIncludes.Count);
        foreach (string header in angleIncludes)
            entries.Add((tierClassifier(header), 0, header));
        foreach (string header in quoteIncludes)
            entries.Add((tierClassifier(header), 1, header));

        entries.Sort(static (a, b) =>
        {
            int cmp = a.Tier.CompareTo(b.Tier);
            if (cmp != 0)
                return cmp;
            cmp = a.QuoteRank.CompareTo(b.QuoteRank);
            if (cmp != 0)
                return cmp;
            return StringComparer.Ordinal.Compare(a.Header, b.Header);
        });

        int? previousTier = null;
        foreach (var entry in entries)
        {
            if (previousTier.HasValue && entry.Tier != previousTier.Value)
                sb.Append('\n');
            sb.Append("#include ");
            sb.Append(entry.Header);
            sb.Append('\n');
            previousTier = entry.Tier;
        }
        return sb.ToString();
    }
}
