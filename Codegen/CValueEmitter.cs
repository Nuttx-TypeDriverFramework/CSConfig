using System.Globalization;
using System.Text;
using CSConfig.Hardware;

namespace CSConfig.Codegen;

public sealed class CValueEmitContext
{
    public Func<IDeviceNode, string>? ResolveNodeRef { get; init; }
    public Func<IProviderNode, string>? ResolveProviderRef { get; init; }
    public Func<StorageRequest, string>? ResolveStorageRef { get; init; }
    public Func<CBytes, string>? ResolveBytesRef { get; init; }
}

public static class CValueEmitter
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private const string LowerHexDigits = "0123456789abcdef";

    public static string EmitInitializer(CValue value, CValueEmitContext? context = null, int indentLevel = 0)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (indentLevel < 0)
            throw new ArgumentOutOfRangeException(nameof(indentLevel), "Indent level must be non-negative.");

        return value switch
        {
            CInt integer => FormatInt(integer),
            CBool boolean => boolean.Value ? "true" : "false",
            CStr str => EscapeStringLiteral(str.Value),
            CBytes bytes => EmitBytes(bytes, context),
            CIdent ident => FormatIdent(ident),
            CNull => "NULL",
            CRefNode nodeRef => ResolveRef(context?.ResolveNodeRef, nodeRef.Node, "CRefNode"),
            CRefProvider providerRef => ResolveRef(context?.ResolveProviderRef, providerRef.Provider, "CRefProvider"),
            CRefStorage storageRef => ResolveRef(context?.ResolveStorageRef, storageRef.Storage, "CRefStorage"),
            CStruct structVal => EmitStruct(structVal, context, indentLevel),
            CArray arrayVal => EmitArray(arrayVal, context, indentLevel),
            _ => throw new InvalidDataException($"Unsupported CValue subtype '{value.GetType().Name}'.")
        };
    }

    public static string EscapeStringLiteral(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        byte[] utf8;
        try
        {
            utf8 = StrictUtf8.GetBytes(value);
        }
        catch (EncoderFallbackException ex)
        {
            throw new InvalidDataException("String literal contains invalid Unicode surrogate sequence.", ex);
        }

        var sb = new StringBuilder(utf8.Length + 2);
        sb.Append('"');
        foreach (byte b in utf8)
        {
            switch (b)
            {
                case (byte)'"':
                    sb.Append("\\\"");
                    break;
                case (byte)'\\':
                    sb.Append("\\\\");
                    break;
                case (byte)'?':
                    sb.Append("\\?");
                    break;
                case (byte)'\n':
                    sb.Append("\\n");
                    break;
                case (byte)'\r':
                    sb.Append("\\r");
                    break;
                case (byte)'\t':
                    sb.Append("\\t");
                    break;
                case >= 0x20 and <= 0x7E:
                    sb.Append((char)b);
                    break;
                default:
                    sb.Append('\\');
                    sb.Append((char)('0' + ((b >> 6) & 7)));
                    sb.Append((char)('0' + ((b >> 3) & 7)));
                    sb.Append((char)('0' + (b & 7)));
                    break;
            }
        }
        sb.Append('"');
        return sb.ToString();
    }

    public static void AppendHexByteRows(
        StringBuilder sb,
        ReadOnlySpan<byte> data,
        int bytesPerLine = 16,
        string indent = "  ",
        string lineSuffix = "")
    {
        ArgumentNullException.ThrowIfNull(sb);
        ArgumentNullException.ThrowIfNull(indent);
        ArgumentNullException.ThrowIfNull(lineSuffix);
        if (bytesPerLine <= 0)
            throw new ArgumentOutOfRangeException(nameof(bytesPerLine), "Bytes per line must be positive.");

        for (int i = 0; i < data.Length; i += bytesPerLine)
        {
            sb.Append(indent);
            int end = Math.Min(data.Length, i + bytesPerLine);
            for (int j = i; j < end; j++)
            {
                if (j > i)
                    sb.Append(", ");
                AppendHexByte(sb, data[j]);
            }
            if (end < data.Length)
                sb.Append(',');
            if (lineSuffix.Length > 0)
                sb.Append(lineSuffix);
            sb.Append('\n');
        }
    }

    private static void AppendHexByte(StringBuilder sb, byte value)
    {
        sb.Append("0x");
        sb.Append(LowerHexDigits[value >> 4]);
        sb.Append(LowerHexDigits[value & 0x0F]);
        sb.Append('u');
    }

    private static string FormatInt(CInt integer)
    {
        if (!CValueValidation.TryValidateIntRange(integer.Value, integer.Kind, out string? error))
            throw new InvalidDataException(error);

        ulong val = integer.Value;
        return integer.Kind switch
        {
            CIntKind.U8 or CIntKind.U16 or CIntKind.U32 =>
                val.ToString(CultureInfo.InvariantCulture) + "u",
            CIntKind.U64 =>
                val.ToString(CultureInfo.InvariantCulture) + "ULL",
            CIntKind.Size =>
                val <= uint.MaxValue
                    ? val.ToString(CultureInfo.InvariantCulture) + "u"
                    : val.ToString(CultureInfo.InvariantCulture) + "ULL",
            CIntKind.UIntPtr =>
                val <= uint.MaxValue
                    ? string.Create(CultureInfo.InvariantCulture, $"0x{val:x8}u")
                    : string.Create(CultureInfo.InvariantCulture, $"0x{val:x16}ULL"),
            CIntKind.Hex32 =>
                string.Create(CultureInfo.InvariantCulture, $"0x{val:x8}u"),
            CIntKind.Hex64 =>
                string.Create(CultureInfo.InvariantCulture, $"0x{val:x16}ULL"),
            CIntKind.I8 or CIntKind.I16 =>
                unchecked((long)val).ToString(CultureInfo.InvariantCulture),
            CIntKind.I32 =>
                unchecked((long)val) == int.MinValue
                    ? "(-2147483647 - 1)"
                    : unchecked((long)val).ToString(CultureInfo.InvariantCulture),
            CIntKind.I64 =>
                unchecked((long)val) == long.MinValue
                    ? "(-9223372036854775807LL - 1LL)"
                    : unchecked((long)val).ToString(CultureInfo.InvariantCulture) + "LL",
            _ => throw new InvalidDataException(
                string.Create(CultureInfo.InvariantCulture, $"Unsupported CIntKind '{integer.Kind}'."))
        };
    }

    public static string EmitStaticByteArray(string symbol, CBytes bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (!CValueValidation.IsValidIdentifier(symbol))
            throw new InvalidDataException($"Invalid C symbol identifier '{symbol}'.");
        bytes.ValidateBounds($"symbol '{symbol}'");
        if (bytes.Data.Length == 0)
            throw new InvalidDataException($"Empty CBytes static array for symbol '{symbol}' is forbidden in ISO C11.");

        var sb = new StringBuilder();
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"static const uint8_t {symbol}[{bytes.Data.Length}u] =\n{{\n"));
        AppendHexByteRows(sb, bytes.Data, bytesPerLine: 16, indent: "  ", lineSuffix: "");
        sb.Append("};");
        return sb.ToString();
    }

    private static string EmitBytes(CBytes bytes, CValueEmitContext? context)
    {
        bytes.ValidateBounds();
        if (bytes.Data.Length == 0)
            return "{ .data = NULL, .len = 0u }";

        if (context?.ResolveBytesRef is { } resolver)
        {
            string sym = ResolveRef(resolver, bytes, "CBytes");
            return string.Create(CultureInfo.InvariantCulture, $"{{ .data = {sym}, .len = {(uint)bytes.Data.Length}u }}");
        }

        var sb = new StringBuilder();
        sb.Append("{ .data = (const uint8_t[]){ ");
        for (int i = 0; i < bytes.Data.Length; i++)
        {
            if (i > 0)
                sb.Append(", ");
            AppendHexByte(sb, bytes.Data[i]);
        }
        sb.Append(string.Create(CultureInfo.InvariantCulture, $" }}, .len = {(uint)bytes.Data.Length}u }}"));
        return sb.ToString();
    }

    private static string FormatIdent(CIdent ident)
    {
        if (!CValueValidation.IsValidIdentifier(ident.Name))
            throw new InvalidDataException($"Invalid C identifier '{ident.Name}'.");
        return ident.Name;
    }

    private static string ResolveRef<T>(Func<T, string>? resolver, T target, string kindName)
    {
        if (resolver is null)
            throw new InvalidOperationException($"No resolver callback configured for {kindName}.");
        string result = resolver(target);
        if (string.IsNullOrWhiteSpace(result))
            throw new InvalidDataException($"Resolver for {kindName} returned an empty C expression.");
        return result.Trim();
    }

    private static string EmitStruct(CStruct structVal, CValueEmitContext? context, int indentLevel)
    {
        if (string.IsNullOrWhiteSpace(structVal.Type.Name) ||
            structVal.Type.Name.IndexOfAny([';', '{', '}', '\r', '\n']) >= 0)
        {
            throw new InvalidDataException($"Invalid C struct type name '{structVal.Type.Name}'.");
        }

        if (structVal.Fields.Count == 0)
            return "{ 0 }";

        string outerIndent = new(' ', indentLevel * 2);
        string innerIndent = new(' ', (indentLevel + 1) * 2);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder();
        sb.Append("{\n");

        for (int i = 0; i < structVal.Fields.Count; i++)
        {
            CField field = structVal.Fields[i];
            if (!CValueValidation.IsValidIdentifier(field.Name))
                throw new InvalidDataException($"Invalid C field identifier '{field.Name}' in struct '{structVal.Type.Name}'.");
            if (!seen.Add(field.Name))
                throw new InvalidDataException($"Duplicate C field '{field.Name}' in struct '{structVal.Type.Name}'.");

            string fieldVal = EmitInitializer(field.Value, context, indentLevel + 1);
            sb.Append(innerIndent);
            sb.Append('.');
            sb.Append(field.Name);
            sb.Append(" = ");
            sb.Append(fieldVal);
            if (i + 1 < structVal.Fields.Count)
                sb.Append(',');
            sb.Append('\n');
        }

        sb.Append(outerIndent);
        sb.Append('}');
        return sb.ToString();
    }

    private static string EmitArray(CArray arrayVal, CValueEmitContext? context, int indentLevel)
    {
        if (arrayVal.Items.Count == 0)
            throw new InvalidDataException($"Empty CArray for element '{arrayVal.Element.Name}' is forbidden in ISO C11.");

        string outerIndent = new(' ', indentLevel * 2);
        string innerIndent = new(' ', (indentLevel + 1) * 2);
        var sb = new StringBuilder();
        sb.Append("{\n");

        for (int i = 0; i < arrayVal.Items.Count; i++)
        {
            string itemVal = EmitInitializer(arrayVal.Items[i], context, indentLevel + 1);
            sb.Append(innerIndent);
            sb.Append(itemVal);
            if (i + 1 < arrayVal.Items.Count)
                sb.Append(',');
            sb.Append('\n');
        }

        sb.Append(outerIndent);
        sb.Append('}');
        return sb.ToString();
    }
}
