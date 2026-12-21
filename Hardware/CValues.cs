namespace CSConfig.Hardware;

public sealed record CType(string Name, string Header);

public enum CIntKind
{
    U8,
    I8,
    U16,
    I16,
    U32,
    I32,
    U64,
    I64,
    Size,
    UIntPtr,
    Hex32,
    Hex64
}

public abstract record CValue
{
    private protected CValue() { }
}

public sealed record CInt(ulong Value, CIntKind Kind = CIntKind.U32) : CValue;
public sealed record CBool(bool Value) : CValue;
public sealed record CStr(string Value) : CValue;

public sealed record CBytes(byte[] Data, uint MaxBytes = 0u) : CValue
{
    public const uint HardMaxBytes = 16384u;

    private readonly byte[] data = Data ?? throw new ArgumentNullException(nameof(Data));

    public byte[] Data
    {
        get => data;
        init => data = value ?? throw new ArgumentNullException(nameof(value));
    }

    public uint ResolvedMaxBytes => MaxBytes > 0u ? MaxBytes : Math.Max(1u, (uint)Data.Length);

    public bool TryValidateBounds(out string? error)
    {
        if (ResolvedMaxBytes < 1u || ResolvedMaxBytes > HardMaxBytes)
        {
            error = $"CBytes ResolvedMaxBytes ({ResolvedMaxBytes}) must be within [1, {HardMaxBytes}].";
            return false;
        }

        if ((ulong)Data.Length > ResolvedMaxBytes)
        {
            error = $"CBytes data length ({Data.Length}) exceeds ResolvedMaxBytes ({ResolvedMaxBytes}).";
            return false;
        }

        error = null;
        return true;
    }

    public void ValidateBounds(string? context = null)
    {
        if (!TryValidateBounds(out string? error))
        {
            string prefix = string.IsNullOrEmpty(context) ? string.Empty : $"{context}: ";
            throw new InvalidDataException($"OSCFG_VALUE_RANGE: {prefix}{error}");
        }
    }

    public bool Equals(CBytes? other) =>
        other is not null &&
        ResolvedMaxBytes == other.ResolvedMaxBytes &&
        Data.AsSpan().SequenceEqual(other.Data);

    public override int GetHashCode()
    {
        var h = new HashCode();
        h.Add(ResolvedMaxBytes);
        h.AddBytes(Data);
        return h.ToHashCode();
    }
}

public sealed record CIdent(string Name, string? Header = null, ulong? NumericValue = null, CIntKind NumericKind = CIntKind.U32) : CValue;
public sealed record CField(string Name, CValue Value);
public sealed record CStruct(CType Type, IReadOnlyList<CField> Fields) : CValue;
public sealed record CArray(CType Element, IReadOnlyList<CValue> Items, string? CountField = null) : CValue;

public sealed record CNull : CValue
{
    public static readonly CNull Value = new();
}

public sealed record CRefNode(IDeviceNode Node) : CValue;
public sealed record CRefProvider(IProviderNode Provider) : CValue;
public sealed record CRefStorage(StorageRequest Storage) : CValue;

public sealed record CObjectDecl(string Symbol, CStruct Value);
