using System.Buffers.Binary;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CSConfig.Hardware;

public static class FdtDecoder
{
    private const uint Magic = 0xd00dfeed;
    private const uint FdtBeginNode = 1;
    private const uint FdtEndNode = 2;
    private const uint FdtProp = 3;
    private const uint FdtNop = 4;
    private const uint FdtEnd = 9;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private sealed class DecodedNode
    {
        public required string Name { get; init; }
        public required string Path { get; init; }
        public List<(string Name, byte[] Bytes, int DataOffset)> Properties { get; } = [];
        public List<DecodedNode> Children { get; } = [];
        public HashSet<string> PropertyNames { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ChildNames { get; } = new(StringComparer.Ordinal);
    }

    private sealed record DecodedFdt(
        uint Magic,
        uint TotalSize,
        uint OffDtStruct,
        uint OffDtStrings,
        uint OffMemRsvmap,
        uint Version,
        uint LastCompVersion,
        uint BootCpuidPhys,
        uint SizeDtStrings,
        uint SizeDtStruct,
        List<(ulong Address, ulong Size)> Reservations,
        DecodedNode Root);

    public static string DecodeToJson(ReadOnlySpan<byte> dtb) =>
        DecodeToJsonCore(dtb, requireExactLength: true);

    public static string DecodeRawFdtToJson(ReadOnlySpan<byte> dtb) =>
        DecodeToJsonCore(dtb, requireExactLength: false);

    private static string DecodeToJsonCore(ReadOnlySpan<byte> dtb, bool requireExactLength)
    {
        DecodedFdt fdt = ParseFdt(dtb, requireExactLength);
        ValidateOptionalPlatformIntegrity(dtb[..(int)fdt.TotalSize], fdt.Root);

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions
        {
            Indented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            WriteFdtBody(writer, fdt);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray()) + "\n";
    }

    private static void ValidateOptionalPlatformIntegrity(ReadOnlySpan<byte> fdtImage, DecodedNode root)
    {
        (string Name, byte[] Bytes, int DataOffset)? crcProp = null;
        (string Name, byte[] Bytes, int DataOffset)? verProp = null;
        (string Name, byte[] Bytes, int DataOffset)? fpProp = null;
        (string Name, byte[] Bytes, int DataOffset)? overlayProp = null;
        (string Name, byte[] Bytes, int DataOffset)? derivedProp = null;
        (string Name, byte[] Bytes, int DataOffset)? clockHashProp = null;

        foreach (var prop in root.Properties)
        {
            switch (prop.Name)
            {
                case "crc32":
                    crcProp = prop;
                    break;
                case "format-version":
                    verProp = prop;
                    break;
                case "firmware-fingerprint":
                    fpProp = prop;
                    break;
                case "is-overlay":
                    overlayProp = prop;
                    break;
                case "is-derived":
                    derivedProp = prop;
                    break;
                case "clock-hash":
                    clockHashProp = prop;
                    break;
            }
        }

        if (crcProp is null && verProp is null && fpProp is null && overlayProp is null && derivedProp is null && clockHashProp is null)
            return;

        if (crcProp is not { } crc)
            throw new InvalidDataException("Platform FDT root node is missing 'crc32' property.");
        if (crc.Bytes.Length != 4)
            throw new InvalidDataException($"Invalid root 'crc32' property length {crc.Bytes.Length} (expected 4).");

        uint expectedCrc32 = BinaryPrimitives.ReadUInt32BigEndian(crc.Bytes);
        uint actualCrc32 = Crc32Ieee.ComputeWithZeroedSlot(fdtImage, crc.DataOffset);
        if (actualCrc32 != expectedCrc32)
            throw new InvalidDataException($"DTB CRC32 mismatch: got 0x{actualCrc32:x8}, root 'crc32' says 0x{expectedCrc32:x8}.");

        if (verProp is not { } ver)
            throw new InvalidDataException("Platform FDT root node is missing 'format-version' property.");
        if (ver.Bytes.Length != 4)
            throw new InvalidDataException($"Invalid root 'format-version' property length {ver.Bytes.Length} (expected 4).");
        uint formatVersion = BinaryPrimitives.ReadUInt32BigEndian(ver.Bytes);
        if (formatVersion != PlatformDtbWriter.FormatVersion)
            throw new InvalidDataException($"Unsupported DTB format-version {formatVersion} (expected {PlatformDtbWriter.FormatVersion}).");

        if (clockHashProp is { } ch && ch.Bytes.Length != ClockHash.HashSize)
        {
            throw new InvalidDataException($"Invalid root 'clock-hash' property length {ch.Bytes.Length} (expected {ClockHash.HashSize}).");
        }

        if (overlayProp is { } ov)
        {
            if (ov.Bytes.Length != 4)
                throw new InvalidDataException($"Invalid root 'is-overlay' property length {ov.Bytes.Length} (expected 4).");
            uint isOverlay = BinaryPrimitives.ReadUInt32BigEndian(ov.Bytes);
            if (isOverlay != 1u)
                throw new InvalidDataException($"Invalid root 'is-overlay' value {isOverlay} (expected 1; omit property on base DTB).");
            if (clockHashProp is null)
                throw new InvalidDataException($"Overlay DTB must contain root 'clock-hash' ({ClockHash.HashSize} bytes).");
            if (fpProp is not null)
                throw new InvalidDataException("Overlay DTB must not contain root 'firmware-fingerprint'.");
            if (derivedProp is not null)
                throw new InvalidDataException("Overlay DTB must not contain root 'is-derived'.");
            if (root.ChildNames.Contains("memory-windows") || root.ChildNames.Contains("chosen"))
                throw new InvalidDataException("Overlay DTB must not contain '/memory-windows' or '/chosen'.");
        }

        else if (derivedProp is { } drv)
        {
            if (drv.Bytes.Length != 4)
                throw new InvalidDataException($"Invalid root 'is-derived' property length {drv.Bytes.Length} (expected 4).");
            uint isDerived = BinaryPrimitives.ReadUInt32BigEndian(drv.Bytes);
            if (isDerived > 1u)
                throw new InvalidDataException($"Invalid root 'is-derived' value {isDerived} (expected 0 or 1).");
        }

        if (fpProp is { } fp && fp.Bytes.Length != PlatformDtbWriter.FingerprintSize)
        {
            throw new InvalidDataException($"Invalid root 'firmware-fingerprint' property length {fp.Bytes.Length} (expected {PlatformDtbWriter.FingerprintSize}).");
        }
    }

    private static DecodedFdt ParseFdt(ReadOnlySpan<byte> dtb, bool requireExactLength)
    {
        if (dtb.Length < 40)
            throw new InvalidDataException($"Invalid DTB: file is only {dtb.Length} bytes (expected >= 40-byte FDT header).");

        uint magic = BinaryPrimitives.ReadUInt32BigEndian(dtb[0..4]);
        if (magic != Magic)
            throw new InvalidDataException($"Invalid DTB magic 0x{magic:x8} (expected 0x{Magic:x8}).");

        uint totalSize = BinaryPrimitives.ReadUInt32BigEndian(dtb[4..8]);
        uint offDtStruct = BinaryPrimitives.ReadUInt32BigEndian(dtb[8..12]);
        uint offDtStrings = BinaryPrimitives.ReadUInt32BigEndian(dtb[12..16]);
        uint offMemRsvmap = BinaryPrimitives.ReadUInt32BigEndian(dtb[16..20]);
        uint version = BinaryPrimitives.ReadUInt32BigEndian(dtb[20..24]);
        uint lastCompVersion = BinaryPrimitives.ReadUInt32BigEndian(dtb[24..28]);
        uint bootCpuidPhys = BinaryPrimitives.ReadUInt32BigEndian(dtb[28..32]);
        uint sizeDtStrings = BinaryPrimitives.ReadUInt32BigEndian(dtb[32..36]);
        uint sizeDtStruct = BinaryPrimitives.ReadUInt32BigEndian(dtb[36..40]);

        if (version < 17 || lastCompVersion < 16 || lastCompVersion > 17 || version < lastCompVersion)
            throw new InvalidDataException($"Unsupported DTB version {version} (last_comp_version {lastCompVersion}).");
        if (totalSize < 40 || totalSize > (uint)dtb.Length || (requireExactLength && totalSize != (uint)dtb.Length))
            throw new InvalidDataException($"Invalid DTB totalSize {totalSize} (buffer length {dtb.Length}).");
        if (offDtStruct < 40 || (offDtStruct & 3) != 0 || (ulong)offDtStruct + sizeDtStruct > totalSize || (sizeDtStruct & 3) != 0)
            throw new InvalidDataException("Invalid DTB structure block bounds or alignment.");
        if (offDtStrings < 40 || (ulong)offDtStrings + sizeDtStrings > totalSize)
            throw new InvalidDataException("Invalid DTB strings block bounds.");
        if (offMemRsvmap < 40 || offMemRsvmap >= totalSize || (offMemRsvmap & 7) != 0)
            throw new InvalidDataException("Invalid DTB memory reservation map offset.");

        var image = dtb[..(int)totalSize];
        var reservations = ReadReservations(image[(int)offMemRsvmap..], out int rsvBytes);
        ulong rsvStart = offMemRsvmap;
        ulong rsvEnd = rsvStart + (ulong)rsvBytes;
        ulong structStart = offDtStruct;
        ulong structEnd = structStart + sizeDtStruct;
        ulong stringsStart = offDtStrings;
        ulong stringsEnd = stringsStart + sizeDtStrings;
        if (RangesOverlap(rsvStart, rsvEnd, structStart, structEnd) ||
            RangesOverlap(rsvStart, rsvEnd, stringsStart, stringsEnd) ||
            RangesOverlap(structStart, structEnd, stringsStart, stringsEnd))
        {
            throw new InvalidDataException("Overlapping FDT mem_rsvmap, dt_struct, or dt_strings blocks.");
        }

        var root = ReadStructure(
            image.Slice((int)offDtStruct, (int)sizeDtStruct),
            image.Slice((int)offDtStrings, (int)sizeDtStrings),
            (int)offDtStruct);

        return new DecodedFdt(
            magic, totalSize, offDtStruct, offDtStrings, offMemRsvmap,
            version, lastCompVersion, bootCpuidPhys, sizeDtStrings, sizeDtStruct,
            reservations, root);
    }

    private static void WriteFdtBody(Utf8JsonWriter writer, DecodedFdt fdt)
    {
        writer.WritePropertyName("header");
        writer.WriteStartObject();
        writer.WriteString("magic", $"0x{fdt.Magic:x8}");
        writer.WriteNumber("totalSize", fdt.TotalSize);
        writer.WriteNumber("version", fdt.Version);
        writer.WriteNumber("lastCompVersion", fdt.LastCompVersion);
        writer.WriteNumber("bootCpuidPhys", fdt.BootCpuidPhys);
        writer.WriteNumber("offDtStruct", fdt.OffDtStruct);
        writer.WriteNumber("sizeDtStruct", fdt.SizeDtStruct);
        writer.WriteNumber("offDtStrings", fdt.OffDtStrings);
        writer.WriteNumber("sizeDtStrings", fdt.SizeDtStrings);
        writer.WriteNumber("offMemRsvmap", fdt.OffMemRsvmap);
        writer.WriteEndObject();

        writer.WritePropertyName("memoryReservations");
        writer.WriteStartArray();
        foreach (var (address, size) in fdt.Reservations)
        {
            writer.WriteStartObject();
            writer.WriteString("address", $"0x{address:x16}");
            writer.WriteString("size", $"0x{size:x16}");
            writer.WriteNumber("sizeBytes", size);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();

        writer.WritePropertyName("root");
        WriteNode(writer, fdt.Root);
    }

    private static bool RangesOverlap(ulong aStart, ulong aEnd, ulong bStart, ulong bEnd) =>
        aStart < bEnd && bStart < aEnd;

    private static List<(ulong Address, ulong Size)> ReadReservations(ReadOnlySpan<byte> rsv, out int bytesConsumed)
    {
        var list = new List<(ulong, ulong)>();
        int pos = 0;
        while (true)
        {
            if (pos + 16 > rsv.Length)
                throw new InvalidDataException("Unterminated DTB memory reservation block.");
            ulong address = BinaryPrimitives.ReadUInt64BigEndian(rsv.Slice(pos, 8));
            ulong size = BinaryPrimitives.ReadUInt64BigEndian(rsv.Slice(pos + 8, 8));
            pos += 16;
            if (address == 0 && size == 0)
            {
                bytesConsumed = pos;
                return list;
            }
            list.Add((address, size));
        }
    }

    private static DecodedNode ReadStructure(ReadOnlySpan<byte> structBlock, ReadOnlySpan<byte> stringsBlock, int structBaseOffset)
    {
        var stack = new Stack<DecodedNode>();
        DecodedNode? root = null;
        int pos = 0;
        bool ended = false;

        while (pos < structBlock.Length)
        {
            if (pos + 4 > structBlock.Length)
                throw new InvalidDataException("Truncated FDT token.");
            uint token = BinaryPrimitives.ReadUInt32BigEndian(structBlock.Slice(pos, 4));
            pos += 4;

            switch (token)
            {
                case FdtBeginNode:
                {
                    int nul = structBlock[pos..].IndexOf((byte)0);
                    if (nul < 0)
                        throw new InvalidDataException("Unterminated FDT node name.");
                    string rawName = DecodeUtf8Strict(structBlock.Slice(pos, nul), "FDT node name");
                    pos = Align4((long)pos + nul + 1, structBlock.Length);
                    if (stack.Count == 0)
                    {
                        if (rawName.Length != 0)
                            throw new InvalidDataException($"FDT root node name must be empty, got '{rawName}'.");
                        if (root != null)
                            throw new InvalidDataException("Multiple root nodes in FDT structure block.");
                        root = new DecodedNode { Name = "/", Path = "/" };
                        stack.Push(root);
                    }
                    else
                    {
                        if (rawName.Length == 0)
                            throw new InvalidDataException("FDT child node name must not be empty.");
                        if (rawName.Contains('/'))
                            throw new InvalidDataException($"FDT child node name '{rawName}' must not contain '/'.");
                        var parent = stack.Peek();
                        if (!parent.ChildNames.Add(rawName))
                            throw new InvalidDataException($"Duplicate FDT child node '{rawName}' under '{parent.Path}'.");
                        string childPath = parent.Path == "/" ? "/" + rawName : parent.Path + "/" + rawName;
                        var child = new DecodedNode { Name = rawName, Path = childPath };
                        parent.Children.Add(child);
                        stack.Push(child);
                    }
                    break;
                }

                case FdtEndNode:
                    if (stack.Count == 0)
                        throw new InvalidDataException("Unmatched FDT_END_NODE token.");
                    stack.Pop();
                    break;

                case FdtProp:
                {
                    if (stack.Count == 0 || pos + 8 > structBlock.Length)
                        throw new InvalidDataException("Invalid FDT_PROP token.");
                    uint len = BinaryPrimitives.ReadUInt32BigEndian(structBlock.Slice(pos, 4));
                    uint nameOff = BinaryPrimitives.ReadUInt32BigEndian(structBlock.Slice(pos + 4, 4));
                    pos += 8;
                    if ((ulong)pos + len > (ulong)structBlock.Length)
                        throw new InvalidDataException("FDT property payload exceeds structure block.");
                    string propName = ReadCString(stringsBlock, nameOff);
                    if (propName.Length == 0)
                        throw new InvalidDataException($"Empty FDT property name on '{stack.Peek().Path}'.");
                    var owner = stack.Peek();
                    if (!owner.PropertyNames.Add(propName))
                        throw new InvalidDataException($"Duplicate FDT property '{propName}' on '{owner.Path}'.");
                    int dataOffset = structBaseOffset + pos;
                    byte[] valueBytes = structBlock.Slice(pos, (int)len).ToArray();
                    pos = Align4((long)pos + len, structBlock.Length);
                    owner.Properties.Add((propName, valueBytes, dataOffset));
                    break;
                }

                case FdtNop:
                    break;

                case FdtEnd:
                    if (stack.Count != 0)
                        throw new InvalidDataException("FDT_END encountered with unclosed nodes.");
                    if (pos != structBlock.Length)
                        throw new InvalidDataException($"Trailing data after FDT_END ({structBlock.Length - pos} bytes).");
                    ended = true;
                    break;

                default:
                    throw new InvalidDataException($"Unknown FDT token 0x{token:x8}.");
            }
        }

        if (!ended || root == null)
            throw new InvalidDataException("Missing FDT_END or root node in DTB.");
        return root;
    }

    private static string ReadCString(ReadOnlySpan<byte> block, uint offset)
    {
        if (offset >= (uint)block.Length)
            throw new InvalidDataException($"FDT string offset {offset} out of range ({block.Length}).");
        var slice = block[(int)offset..];
        int nul = slice.IndexOf((byte)0);
        if (nul < 0)
            throw new InvalidDataException($"Unterminated FDT string at offset {offset}.");
        return DecodeUtf8Strict(slice[..nul], $"FDT string at offset {offset}");
    }

    private static string DecodeUtf8Strict(ReadOnlySpan<byte> bytes, string context)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"Invalid UTF-8 in {context}.", ex);
        }
    }

    private static int Align4(long offset, int limit)
    {
        long aligned = (offset + 3L) & ~3L;
        if (aligned < 0 || aligned > limit)
            throw new InvalidDataException("FDT structure padding exceeds structure block bounds.");
        return (int)aligned;
    }

    private static void WriteNode(Utf8JsonWriter writer, DecodedNode node)
    {
        writer.WriteStartObject();
        writer.WriteString("name", node.Name);
        writer.WriteString("path", node.Path);

        bool isAliasNode = node.Path == "/aliases";
        writer.WritePropertyName("properties");
        writer.WriteStartObject();
        foreach (var (propName, propBytes, _) in node.Properties)
        {
            writer.WritePropertyName(propName);
            WritePropertyValue(writer, propName, propBytes, isAliasNode);
        }
        writer.WriteEndObject();

        writer.WritePropertyName("nodes");
        writer.WriteStartObject();
        foreach (var child in node.Children)
        {
            writer.WritePropertyName(child.Name);
            WriteNode(writer, child);
        }
        writer.WriteEndObject();

        writer.WriteEndObject();
    }

    private static void WritePropertyValue(Utf8JsonWriter writer, string propName, byte[] bytes, bool forceKnownString = false)
    {
        writer.WriteStartObject();
        if (bytes.Length == 0)
        {
            writer.WriteString("type", "empty");
            writer.WriteBoolean("value", true);
            writer.WriteNumber("length", 0);
            writer.WriteEndObject();
            return;
        }

        if (TryDecodeStringList(propName, bytes, forceKnownString, out string[]? strings) && strings != null)
        {
            if (strings.Length == 1)
            {
                writer.WriteString("type", "string");
                writer.WriteString("value", strings[0]);
            }
            else
            {
                writer.WriteString("type", "string[]");
                writer.WritePropertyName("value");
                writer.WriteStartArray();
                foreach (string s in strings) writer.WriteStringValue(s);
                writer.WriteEndArray();
            }
            writer.WriteNumber("length", bytes.Length);
            writer.WriteEndObject();
            return;
        }

        if (bytes.Length == 4)
        {
            uint v = BinaryPrimitives.ReadUInt32BigEndian(bytes);
            writer.WriteString("type", "u32");
            writer.WriteNumber("value", v);
            writer.WriteString("hex", $"0x{v:x8}");
            writer.WriteNumber("length", 4);
            writer.WriteEndObject();
            return;
        }

        if (bytes.Length == 8)
        {
            ulong v = BinaryPrimitives.ReadUInt64BigEndian(bytes);
            writer.WriteString("type", "u64");
            writer.WriteNumber("value", v);
            writer.WriteString("hex", $"0x{v:x16}");
            writer.WriteNumber("length", 8);
            writer.WriteEndObject();
            return;
        }

        if ((bytes.Length & 3) == 0)
        {
            writer.WriteString("type", "cells");
            writer.WritePropertyName("cells");
            writer.WriteStartArray();
            for (int i = 0; i < bytes.Length; i += 4)
            {
                uint cell = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(i, 4));
                writer.WriteStringValue($"0x{cell:x8}");
            }
            writer.WriteEndArray();
            writer.WriteString("hex", Convert.ToHexStringLower(bytes));
            writer.WriteNumber("length", bytes.Length);
            writer.WriteEndObject();
            return;
        }

        writer.WriteString("type", "bytes");
        writer.WriteString("hex", Convert.ToHexStringLower(bytes));
        writer.WriteNumber("length", bytes.Length);
        writer.WriteEndObject();
    }

    private static bool TryDecodeStringList(string propName, byte[] bytes, bool forceKnownString, out string[]? strings)
    {
        strings = null;
        if (!forceKnownString && IsKnownNonStringProperty(propName))
            return false;
        if (bytes[^1] != 0)
            return false;

        bool knownString = forceKnownString || IsKnownStringProperty(propName);

        if (bytes.Length == 1)
        {
            if (knownString)
            {
                strings = [""];
                return true;
            }
            return false;
        }

        // Guard against 4-byte or 8-byte integers whose low byte happens to be 0x00 unless clearly printable text
        // or a known string property name.
        if (bytes.Length is 4 or 8 && !knownString)
        {
            if (bytes.AsSpan(0, bytes.Length - 1).Contains((byte)0))
                return false;
            if (!AllAsciiPrintableText(bytes.AsSpan(0, bytes.Length - 1)))
                return false;
        }

        var parts = new List<string>();
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] != 0) continue;
            int segLen = i - start;
            if (segLen == 0)
                return false;
            try
            {
                string decoded = StrictUtf8.GetString(bytes, start, segLen);
                foreach (char ch in decoded)
                {
                    if (char.IsControl(ch) && ch is not ('\t' or '\n' or '\r'))
                        return false;
                }
                parts.Add(decoded);
            }
            catch (DecoderFallbackException)
            {
                return false;
            }
            start = i + 1;
        }

        strings = parts.ToArray();
        return parts.Count > 0;
    }

    private static bool IsKnownNonStringProperty(string name) =>
        name is "crc32" or "format-version" or "firmware-fingerprint"
            or "is-overlay" or "clock-hash"
            or "phandle" or "parent" or "console-phandle" or "count"
            or "init-level" or "is-derived" or "provider" or "kind"
            or "bytes" or "align" or "access" or "cache-policy"
            or "cache-line-bytes" or "cpu-base" or "dma-base" or "size" or "master-mask";

    private static bool IsKnownStringProperty(string name) =>
        name is "compatible" or "model" or "status" or "device_type" or "name" or "label"
            or "board" or "part" or "package" or "cpu" or "architecture"
            or "isa" or "path" or "instance" or "source" or "pull" or "drive" or "stage"
            or "operation" or "resource-kind" or "console-instance" or "board-module"
            or "board-config" or "id" or "version"
            or "driver-symbol" or "storage-name" or "memory-domain" or "symbol"
            or "family" or "console" or "provider-symbol"
        || name.EndsWith("-path", StringComparison.Ordinal)
        || name.EndsWith("-compatible", StringComparison.Ordinal)
        || name.EndsWith("-name", StringComparison.Ordinal);

    private static bool AllAsciiPrintableText(ReadOnlySpan<byte> span)
    {
        foreach (byte b in span)
        {
            if (b is < 0x20 or > 0x7e)
                return false;
        }
        return true;
    }
}
