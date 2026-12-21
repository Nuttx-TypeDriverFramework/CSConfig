using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace CSConfig.Hardware;

public static class CValueHasher
{
    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static void AppendU32(IncrementalHash sha, uint value)
    {
        ArgumentNullException.ThrowIfNull(sha);
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, value);
        sha.AppendData(buf);
    }

    public static void AppendU64(IncrementalHash sha, ulong value)
    {
        ArgumentNullException.ThrowIfNull(sha);
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(buf, value);
        sha.AppendData(buf);
    }

    public static void AppendBool(IncrementalHash sha, bool value)
    {
        ArgumentNullException.ThrowIfNull(sha);
        sha.AppendData([value ? (byte)1 : (byte)0]);
    }

    public static void AppendStr(IncrementalHash sha, string value)
    {
        ArgumentNullException.ThrowIfNull(sha);
        ArgumentNullException.ThrowIfNull(value);
        byte[] utf8;
        try
        {
            utf8 = StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException)
        {
            throw new InvalidDataException("OSCFG_CONFIG_MISSING: String value contains invalid Unicode surrogate sequence.");
        }
        AppendU32(sha, checked((uint)utf8.Length));
        sha.AppendData(utf8);
    }

    public static void AppendCValue(IncrementalHash sha, CValue? value)
    {
        ArgumentNullException.ThrowIfNull(sha);
        if (value is null)
        {
            AppendU32(sha, 0u);
            return;
        }

        switch (value)
        {
            case CInt i:
                if (!CValueValidation.TryValidateIntRange(i.Value, i.Kind, out string? intErr))
                    throw new InvalidDataException($"OSCFG_CONFIG_MISSING: {intErr}");
                AppendU32(sha, 1u);
                AppendU32(sha, (uint)i.Kind);
                AppendU64(sha, i.Value);
                break;

            case CBool b:
                AppendU32(sha, 2u);
                AppendBool(sha, b.Value);
                break;

            case CStr s:
                if (!CValueValidation.TryValidateStrictUtf8String(s.Value, out string? strErr))
                    throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CStr value {strErr}");
                AppendU32(sha, 3u);
                AppendStr(sha, s.Value);
                break;

            case CIdent id:
                if (!CValueValidation.IsValidIdentifier(id.Name))
                    throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CIdent has invalid C identifier '{id.Name ?? "<null>"}'.");
                AppendU32(sha, 4u);
                AppendStr(sha, id.Name);
                AppendStr(sha, id.Header ?? string.Empty);
                AppendBool(sha, id.NumericValue.HasValue);
                if (id.NumericValue is ulong nv)
                {
                    if (!CValueValidation.TryValidateIntRange(nv, id.NumericKind, out string? identErr))
                        throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CIdent '{id.Name}': {identErr}");
                    AppendU32(sha, (uint)id.NumericKind);
                    AppendU64(sha, nv);
                }
                break;

            case CNull:
                AppendU32(sha, 5u);
                break;

            case CStruct st:
                if (!CValueValidation.IsValidStructType(st.Type))
                    throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CStruct has invalid type name '{st.Type?.Name ?? "<null>"}'.");
                if (st.Fields is null)
                    throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CStruct '{st.Type.Name}' Fields must not be null.");
                AppendU32(sha, 6u);
                AppendStr(sha, st.Type.Name);
                AppendStr(sha, st.Type.Header ?? string.Empty);
                AppendU32(sha, checked((uint)st.Fields.Count));
                var seenFields = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < st.Fields.Count; i++)
                {
                    var f = st.Fields[i];
                    if (f is null)
                        throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CStruct '{st.Type.Name}' field[{i}] must not be null.");
                    if (!CValueValidation.IsValidIdentifier(f.Name))
                        throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CStruct '{st.Type.Name}' has invalid field identifier '{f.Name ?? "<null>"}'.");
                    if (!seenFields.Add(f.Name))
                        throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CStruct '{st.Type.Name}' contains duplicate field '{f.Name}'.");
                    if (f.Value is null)
                        throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CStruct '{st.Type.Name}' field '{f.Name}' value must not be null.");
                    AppendStr(sha, f.Name);
                    AppendCValue(sha, f.Value);
                }
                break;

            case CArray arr:
                if (!CValueValidation.IsValidArrayElementType(arr.Element))
                    throw new InvalidDataException("OSCFG_CONFIG_MISSING: CArray has null or unnamed element type.");
                if (arr.Items is null)
                    throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CArray '{arr.Element.Name}' Items must not be null.");
                if (arr.Items.Count == 0 && !CValueValidation.IsScalarArrayElementTypeName(arr.Element.Name))
                    throw new InvalidDataException($"OSCFG_CONFIG_MISSING: Empty CArray for element '{arr.Element.Name}' is forbidden in ISO C11.");
                AppendU32(sha, 7u);
                AppendStr(sha, arr.Element.Name);
                AppendStr(sha, arr.Element.Header ?? string.Empty);
                AppendStr(sha, arr.CountField ?? string.Empty);
                AppendU32(sha, checked((uint)arr.Items.Count));
                for (int i = 0; i < arr.Items.Count; i++)
                {
                    CValue? item = arr.Items[i];
                    if (item is null)
                        throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CArray '{arr.Element.Name}' item[{i}] must not be null.");
                    AppendCValue(sha, item);
                }
                break;

            case CBytes bytes:
                if (!bytes.TryValidateBounds(out string? bytesErr))
                    throw new InvalidDataException($"OSCFG_VALUE_RANGE: CBytes {bytesErr}");
                AppendU32(sha, 8u);
                AppendU32(sha, bytes.ResolvedMaxBytes);
                AppendU32(sha, checked((uint)bytes.Data.Length));
                sha.AppendData(bytes.Data);
                break;

            case CRefNode rn:
                AppendU32(sha, 9u);
                AppendBool(sha, rn.Node is not null);
                AppendStr(sha, rn.Node?.Name ?? string.Empty);
                break;

            case CRefProvider rp:
                AppendU32(sha, 10u);
                AppendBool(sha, rp.Provider is not null);
                AppendStr(sha, rp.Provider?.Symbol ?? string.Empty);
                break;

            case CRefStorage rs:
                AppendU32(sha, 11u);
                AppendBool(sha, rs.Storage is not null);
                if (rs.Storage is not null)
                {
                    if (!CValueValidation.TryValidateSingleLineStrictUtf8(rs.Storage.Name, out string? stNameErr))
                        throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CRefStorage Name {stNameErr}");
                    if (string.IsNullOrWhiteSpace(rs.Storage.Name))
                        throw new InvalidDataException("OSCFG_CONFIG_MISSING: CRefStorage Name must not be empty or whitespace.");
                    if (!CValueValidation.TryNormalizeOptionalSingleLineStrictUtf8(rs.Storage.MemoryDomain, out string? normDom, out string? stDomErr))
                        throw new InvalidDataException($"OSCFG_CONFIG_MISSING: CRefStorage MemoryDomain {stDomErr}");
                    AppendStr(sha, rs.Storage.Name);
                    AppendU32(sha, rs.Storage.Bytes);
                    AppendU32(sha, rs.Storage.Align);
                    AppendStr(sha, normDom ?? string.Empty);
                }
                else
                {
                    AppendStr(sha, string.Empty);
                    AppendU32(sha, 0u);
                    AppendU32(sha, 0u);
                    AppendStr(sha, string.Empty);
                }
                break;

            default:
                throw new NotSupportedException($"Unsupported CValue type '{value.GetType().FullName}' in CValueHasher.");
        }
    }
}
