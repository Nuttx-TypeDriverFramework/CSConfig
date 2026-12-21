using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace CSConfig.Hardware;

public static class CValueValidation
{
    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static bool IsValidIdentifier([NotNullWhen(true)] string? identifier)
    {
        if (string.IsNullOrEmpty(identifier))
            return false;
        if (!(char.IsAsciiLetter(identifier[0]) || identifier[0] == '_'))
            return false;
        for (int i = 1; i < identifier.Length; i++)
        {
            if (!(char.IsAsciiLetterOrDigit(identifier[i]) || identifier[i] == '_'))
                return false;
        }
        return true;
    }

    public static bool TryValidateIntRange(ulong value, CIntKind kind, [NotNullWhen(false)] out string? error)
    {
        error = kind switch
        {
            CIntKind.U8 when value > byte.MaxValue =>
                string.Create(CultureInfo.InvariantCulture, $"CInt value {value} exceeds U8 range [0, {byte.MaxValue}]."),
            CIntKind.U16 when value > ushort.MaxValue =>
                string.Create(CultureInfo.InvariantCulture, $"CInt value {value} exceeds U16 range [0, {ushort.MaxValue}]."),
            CIntKind.U32 when value > uint.MaxValue =>
                string.Create(CultureInfo.InvariantCulture, $"CInt value {value} exceeds U32 range [0, {uint.MaxValue}]."),
            CIntKind.Hex32 when value > uint.MaxValue =>
                string.Create(CultureInfo.InvariantCulture, $"CInt value 0x{value:x} exceeds Hex32 range."),
            CIntKind.I8 when unchecked((long)value) is < sbyte.MinValue or > sbyte.MaxValue =>
                string.Create(CultureInfo.InvariantCulture, $"CInt value {unchecked((long)value)} exceeds I8 range [{sbyte.MinValue}, {sbyte.MaxValue}]."),
            CIntKind.I16 when unchecked((long)value) is < short.MinValue or > short.MaxValue =>
                string.Create(CultureInfo.InvariantCulture, $"CInt value {unchecked((long)value)} exceeds I16 range [{short.MinValue}, {short.MaxValue}]."),
            CIntKind.I32 when unchecked((long)value) is < int.MinValue or > int.MaxValue =>
                string.Create(CultureInfo.InvariantCulture, $"CInt value {unchecked((long)value)} exceeds I32 range [{int.MinValue}, {int.MaxValue}]."),
            CIntKind.U8 or CIntKind.U16 or CIntKind.U32 or CIntKind.Hex32
                or CIntKind.I8 or CIntKind.I16 or CIntKind.I32
                or CIntKind.U64 or CIntKind.I64 or CIntKind.Size
                or CIntKind.UIntPtr or CIntKind.Hex64 => null,
            _ => string.Create(CultureInfo.InvariantCulture, $"Unsupported CIntKind '{kind}'.")
        };
        return error is null;
    }

    public static CIntKind NormalizeIntKind(CIntKind kind) => kind switch
    {
        CIntKind.Hex32 => CIntKind.U32,
        CIntKind.Hex64 => CIntKind.U64,
        _ => kind
    };

    public static bool TryValidateStrictUtf8String([NotNullWhen(true)] string? value, [NotNullWhen(false)] out string? error) =>
        TryValidateStrictUtf8Core(value, allowMultilineWhitespace: true, out error);

    public static bool TryValidateSingleLineStrictUtf8([NotNullWhen(true)] string? value, [NotNullWhen(false)] out string? error) =>
        TryValidateStrictUtf8Core(value, allowMultilineWhitespace: false, out error);

    public static bool TryNormalizeOptionalSingleLineStrictUtf8(
        string? raw,
        out string? trimmed,
        [NotNullWhen(false)] out string? error)
    {
        if (raw is null)
        {
            trimmed = null;
            error = null;
            return true;
        }

        if (!TryValidateSingleLineStrictUtf8(raw, out error))
        {
            trimmed = null;
            return false;
        }

        trimmed = string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
        return true;
    }

    private static bool TryValidateStrictUtf8Core(
        string? value,
        bool allowMultilineWhitespace,
        [NotNullWhen(false)] out string? error)
    {
        if (value is null)
        {
            error = "must not be null.";
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (c == '\0')
            {
                error = "contains embedded NUL character.";
                return false;
            }
            bool isDisallowedControl = allowMultilineWhitespace
                ? (c < 0x20 && c is not ('\t' or '\n' or '\r'))
                : (c < 0x20 || c == 0x7F);
            if (isDisallowedControl)
            {
                error = string.Create(CultureInfo.InvariantCulture, $"contains disallowed ASCII control character (0x{(int)c:X2}).");
                return false;
            }
        }

        try
        {
            _ = StrictUtf8.GetByteCount(value);
            error = null;
            return true;
        }
        catch (EncoderFallbackException)
        {
            error = "contains invalid Unicode surrogate sequence.";
            return false;
        }
    }

    public static bool TryInferScalarArrayElement(string? cTypeName, out CIntKind kind, out bool isBool)
    {
        isBool = false;
        switch (cTypeName?.Trim())
        {
            case "uint8_t":   kind = CIntKind.U8;      return true;
            case "int8_t":    kind = CIntKind.I8;      return true;
            case "uint16_t":  kind = CIntKind.U16;     return true;
            case "int16_t":   kind = CIntKind.I16;     return true;
            case "uint32_t":  kind = CIntKind.U32;     return true;
            case "int32_t":   kind = CIntKind.I32;     return true;
            case "uint64_t":  kind = CIntKind.U64;     return true;
            case "int64_t":   kind = CIntKind.I64;     return true;
            case "size_t":    kind = CIntKind.Size;    return true;
            case "uintptr_t": kind = CIntKind.UIntPtr; return true;
            case "bool":      kind = CIntKind.U8;      isBool = true; return true;
            default:          kind = CIntKind.U32;     return false;
        }
    }

    public static bool IsScalarArrayElementTypeName(string? cTypeName) =>
        TryInferScalarArrayElement(cTypeName, out _, out _);

    public static bool IsValidStructType([NotNullWhen(true)] CType? type) =>
        type is not null &&
        !string.IsNullOrWhiteSpace(type.Name) &&
        type.Name.IndexOfAny([';', '{', '}', '\r', '\n']) < 0;

    public static bool IsValidArrayElementType([NotNullWhen(true)] CType? element) =>
        element is not null && !string.IsNullOrWhiteSpace(element.Name);

    public static bool HasValidStructure(CValue? value)
    {
        switch (value)
        {
            case null:
                return false;
            case CBytes bytes:
                return bytes.TryValidateBounds(out _);
            case CInt or CBool or CStr or CIdent or CNull or CRefNode or CRefProvider or CRefStorage:
                return true;
            case CStruct st:
                if (!IsValidStructType(st.Type) || st.Fields is null)
                    return false;
                var seenFields = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < st.Fields.Count; i++)
                {
                    CField? field = st.Fields[i];
                    if (field is null ||
                        !IsValidIdentifier(field.Name) ||
                        !seenFields.Add(field.Name) ||
                        !HasValidStructure(field.Value))
                    {
                        return false;
                    }
                }
                return true;
            case CArray arr:
                if (!IsValidArrayElementType(arr.Element) || arr.Items is null)
                    return false;
                if (arr.Items.Count == 0 && !IsScalarArrayElementTypeName(arr.Element.Name))
                    return false;
                for (int i = 0; i < arr.Items.Count; i++)
                {
                    if (!HasValidStructure(arr.Items[i]))
                        return false;
                }
                return true;
            default:
                return false;
        }
    }

    public static void ValidateCValue(
        CValue? value,
        SourceRef source,
        string subjectLabel,
        ValidationContext ctx,
        IReadOnlySet<IDeviceNode>? validDevices = null,
        IReadOnlyDictionary<string, IProviderNode>? validProviders = null,
        IReadOnlySet<StorageRequest>? validStorage = null,
        Dictionary<string, (ulong Value, CIntKind Kind)>? numericIdents = null,
        bool checkNullNodeRef = false,
        bool checkUnknownDevices = true,
        Action<CRefStorage, string>? onStorageRef = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(ctx);

        if (value is null)
        {
            ctx.Error(source, "OSCFG_CONFIG_MISSING", $"{subjectLabel} must not be null.");
            return;
        }

        switch (value)
        {
            case CInt i:
                if (!TryValidateIntRange(i.Value, i.Kind, out string? intErr))
                    ctx.Error(source, "OSCFG_CONFIG_MISSING", $"{subjectLabel}: {intErr}");
                break;

            case CBool:
            case CNull:
                break;

            case CStr s:
                if (!TryValidateStrictUtf8String(s.Value, out string? strErr))
                    ctx.Error(source, "OSCFG_CONFIG_MISSING", $"{subjectLabel} {strErr}");
                break;

            case CBytes bytes:
                if (!bytes.TryValidateBounds(out string? bytesErr))
                    ctx.Error(source, "OSCFG_VALUE_RANGE", $"{subjectLabel}: {bytesErr}");
                break;

            case CIdent id:
                if (!IsValidIdentifier(id.Name))
                {
                    ctx.Error(source, "OSCFG_CONFIG_MISSING",
                        $"{subjectLabel} has invalid C identifier '{id.Name ?? "<null>"}'.");
                }
                else if (id.NumericValue is ulong num)
                {
                    if (!TryValidateIntRange(num, id.NumericKind, out string? identErr))
                        ctx.Error(source, "OSCFG_CONFIG_MISSING", $"{subjectLabel}: {identErr}");
                    RecordNumericIdent(id.Name, num, id.NumericKind, source, subjectLabel, numericIdents, ctx);
                }
                break;

            case CRefNode rn:
                if (rn.Node is null)
                {
                    if (checkNullNodeRef || validDevices is not null)
                    {
                        ctx.Error(source, "OSCFG_TOPOLOGY",
                            $"{subjectLabel}: CRefNode references a null device.");
                    }
                }
                else if (checkUnknownDevices && validDevices is not null && !validDevices.Contains(rn.Node))
                {
                    ctx.Error(source, "OSCFG_TOPOLOGY",
                        $"{subjectLabel}: CRefNode references unknown device '{rn.Node.Name}'.");
                }
                break;

            case CRefProvider rp:
                if (validProviders is not null)
                {
                    if (rp.Provider is null || string.IsNullOrWhiteSpace(rp.Provider.Symbol))
                    {
                        ctx.Error(source, "OSCFG_TOPOLOGY",
                            $"{subjectLabel}: CRefProvider references a null or unnamed provider.");
                    }
                    else if (!validProviders.TryGetValue(rp.Provider.Symbol, out var reg) || !ReferenceEquals(reg, rp.Provider))
                    {
                        ctx.Error(source, "OSCFG_TOPOLOGY",
                            $"{subjectLabel}: CRefProvider references unknown provider '{rp.Provider.Symbol}'.");
                    }
                }
                break;

            case CRefStorage rs:
                if (onStorageRef is not null)
                {
                    onStorageRef(rs, subjectLabel);
                }
                else if (rs.Storage is null)
                {
                    ctx.Error(source, "OSCFG_TOPOLOGY",
                        $"{subjectLabel}: CRefStorage references a null StorageRequest.");
                }
                else if (validStorage is not null && !validStorage.Contains(rs.Storage))
                {
                    ctx.Error(source, "OSCFG_TOPOLOGY",
                        $"{subjectLabel}: CRefStorage references undeclared storage '{rs.Storage.Name}'.");
                }
                break;

            case CStruct st:
            {
                string structName = st.Type?.Name ?? "<null>";
                if (!IsValidStructType(st.Type))
                {
                    ctx.Error(source, "OSCFG_CONFIG_MISSING",
                        $"{subjectLabel} has invalid C struct type name '{structName}'.");
                }
                if (st.Fields is null)
                {
                    ctx.Error(source, "OSCFG_CONFIG_MISSING",
                        $"{subjectLabel} struct '{structName}' Fields must not be null.");
                    break;
                }
                var seenFields = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < st.Fields.Count; i++)
                {
                    CField? field = st.Fields[i];
                    if (field is null)
                    {
                        ctx.Error(source, "OSCFG_CONFIG_MISSING",
                            $"{subjectLabel} struct '{structName}' field[{i}] must not be null.");
                        continue;
                    }
                    string fieldLabel = string.IsNullOrEmpty(field.Name) ? $"[{i}]" : field.Name;
                    if (!IsValidIdentifier(field.Name))
                    {
                        ctx.Error(source, "OSCFG_CONFIG_MISSING",
                            $"{subjectLabel}: invalid C field identifier '{field.Name ?? "<null>"}' in struct '{structName}'.");
                    }
                    else if (!seenFields.Add(field.Name))
                    {
                        ctx.Error(source, "OSCFG_CONFIG_MISSING",
                            $"{subjectLabel}: duplicate C field '{field.Name}' in struct '{structName}'.");
                    }
                    ValidateCValue(
                        field.Value,
                        source,
                        $"{subjectLabel}.{fieldLabel}",
                        ctx,
                        validDevices,
                        validProviders,
                        validStorage,
                        numericIdents,
                        checkNullNodeRef,
                        checkUnknownDevices,
                        onStorageRef);
                }
                break;
            }

            case CArray arr:
                if (!IsValidArrayElementType(arr.Element))
                {
                    ctx.Error(source, "OSCFG_CONFIG_MISSING",
                        $"{subjectLabel} has null or unnamed CArray element type.");
                }
                if (arr.Items is null)
                {
                    ctx.Error(source, "OSCFG_CONFIG_MISSING",
                        $"{subjectLabel} CArray Items must not be null.");
                    break;
                }
                if (arr.Items.Count == 0 &&
                    IsValidArrayElementType(arr.Element) &&
                    !IsScalarArrayElementTypeName(arr.Element.Name))
                {
                    ctx.Error(source, "OSCFG_CONFIG_MISSING",
                        $"{subjectLabel}: empty CArray for element '{arr.Element.Name}' is forbidden in ISO C11.");
                }
                for (int i = 0; i < arr.Items.Count; i++)
                {
                    ValidateCValue(
                        arr.Items[i],
                        source,
                        $"{subjectLabel}[{i}]",
                        ctx,
                        validDevices,
                        validProviders,
                        validStorage,
                        numericIdents,
                        checkNullNodeRef,
                        checkUnknownDevices,
                        onStorageRef);
                }
                break;

            default:
                ctx.Error(source, "OSCFG_CONFIG_MISSING",
                    $"{subjectLabel}: unsupported CValue subtype '{value.GetType().Name}'.");
                break;
        }
    }

    public static void TrackNumericIdents(
        CValue? value,
        SourceRef source,
        string subjectLabel,
        Dictionary<string, (ulong Value, CIntKind Kind)> numericIdents,
        ValidationContext ctx)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(numericIdents);
        ArgumentNullException.ThrowIfNull(ctx);

        switch (value)
        {
            case CIdent id when IsValidIdentifier(id.Name) && id.NumericValue is ulong num:
                RecordNumericIdent(id.Name, num, id.NumericKind, source, subjectLabel, numericIdents, ctx);
                break;

            case CStruct st when st.Fields is not null:
                for (int i = 0; i < st.Fields.Count; i++)
                {
                    CField? field = st.Fields[i];
                    if (field is not null)
                    {
                        string fieldLabel = string.IsNullOrEmpty(field.Name) ? $"[{i}]" : field.Name;
                        TrackNumericIdents(field.Value, source, $"{subjectLabel}.{fieldLabel}", numericIdents, ctx);
                    }
                }
                break;

            case CArray arr when arr.Items is not null:
                for (int i = 0; i < arr.Items.Count; i++)
                    TrackNumericIdents(arr.Items[i], source, $"{subjectLabel}[{i}]", numericIdents, ctx);
                break;
        }
    }

    private static void RecordNumericIdent(
        string name,
        ulong num,
        CIntKind kind,
        SourceRef source,
        string subjectLabel,
        Dictionary<string, (ulong Value, CIntKind Kind)>? numericIdents,
        ValidationContext ctx)
    {
        if (numericIdents is null)
            return;

        if (numericIdents.TryGetValue(name, out var existing))
        {
            if (existing.Value != num || existing.Kind != kind)
            {
                ctx.Error(source, "OSCFG_CONFIG_MISSING",
                    $"{subjectLabel}: conflicting numeric values for CIdent '{name}' ({existing.Value}:{existing.Kind} vs {num}:{kind}).");
            }
        }
        else
        {
            numericIdents[name] = (num, kind);
        }
    }
}
