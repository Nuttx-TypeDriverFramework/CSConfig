using System.Buffers.Binary;
using System.Text;

namespace CSConfig.Hardware;

public sealed class DtbWriter
{
    private const uint Magic = 0xd00dfeed;
    private static readonly UTF8Encoding StrictUtf8 =
        new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private readonly MemoryStream structure = new();
    private readonly MemoryStream strings = new();
    private readonly Dictionary<string, uint> stringOffsets = new(StringComparer.Ordinal);
    private readonly Stack<HashSet<string>> nodeProperties = new();
    private readonly Stack<HashSet<string>> nodeChildren = new();
    private int depth;
    private bool rootStarted;
    private bool finished;

    public void BeginNode(string name)
    {
        CheckOpen();
        if (name is null)
            throw Bad("node name must not be null");
        if (!rootStarted)
        {
            if (name.Length != 0) throw Bad("root node name must be empty");
            rootStarted = true;
        }
        else if (depth == 0 || name.Length == 0 || name.Contains('/') ||
            name.Contains('\0') || !nodeChildren.Peek().Add(name))
            throw Bad("invalid child node name");

        byte[] bytes;
        try
        {
            bytes = StrictUtf8.GetBytes(name);
        }
        catch (EncoderFallbackException)
        {
            throw Bad("invalid Unicode surrogate sequence in node name");
        }

        Word(structure, 1);
        structure.Write(bytes);
        structure.WriteByte(0);
        Pad(structure);
        depth++;
        nodeProperties.Push(new(StringComparer.Ordinal));
        nodeChildren.Push(new(StringComparer.Ordinal));
    }

    public void Property(string name, ReadOnlySpan<byte> bytes)
    {
        CheckOpen();
        if (depth == 0 || string.IsNullOrEmpty(name) || name.Contains('\0') ||
            name.Contains('/') || name.Any(character => character is < '!' or > '~') ||
            !nodeProperties.Peek().Add(name))
            throw Bad("invalid DTB property");
        if (!stringOffsets.TryGetValue(name, out var offset))
        {
            offset = checked((uint)strings.Length);
            var encoded = Encoding.ASCII.GetBytes(name);
            strings.Write(encoded);
            strings.WriteByte(0);
            stringOffsets.Add(name, offset);
        }
        Word(structure, 3);
        Word(structure, checked((uint)bytes.Length));
        Word(structure, offset);
        structure.Write(bytes);
        Pad(structure);
    }

    public void PropertyEmpty(string name) => Property(name, ReadOnlySpan<byte>.Empty);

    public void PropertyU32(string name, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        Property(name, bytes);
    }

    public void PropertyU64(string name, ulong value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        Property(name, bytes);
    }

    public void PropertyCells(string name, ReadOnlySpan<uint> cells)
    {
        int byteCount = checked(cells.Length * 4);
        byte[]? rented = byteCount <= 256 ? null : new byte[byteCount];
        Span<byte> buffer = byteCount <= 256 ? stackalloc byte[byteCount] : rented;
        for (int i = 0; i < cells.Length; i++)
            BinaryPrimitives.WriteUInt32BigEndian(buffer.Slice(i * 4, 4), cells[i]);
        Property(name, buffer);
    }

    public void PropertyString(string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!CValueValidation.TryValidateStrictUtf8String(value, out string? strErr))
            throw Bad($"string property '{name}' {strErr}");

        int byteCount = StrictUtf8.GetByteCount(value);
        byte[]? rented = byteCount + 1 <= 256 ? null : new byte[byteCount + 1];
        Span<byte> buffer = byteCount + 1 <= 256 ? stackalloc byte[byteCount + 1] : rented;
        StrictUtf8.GetBytes(value, buffer);
        buffer[byteCount] = 0;
        Property(name, buffer);
    }

    public void PropertyStringList(string name, IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        using var ms = new MemoryStream();
        int count = 0;
        foreach (string item in values)
        {
            if (!CValueValidation.TryValidateStrictUtf8String(item, out string? strErr))
                throw Bad($"string list property '{name}' element {strErr}");
            byte[] encoded = StrictUtf8.GetBytes(item);
            ms.Write(encoded);
            ms.WriteByte(0);
            count++;
        }

        if (count == 0)
            throw Bad($"string list property '{name}' must not be empty");

        Property(name, ms.GetBuffer().AsSpan(0, checked((int)ms.Length)));
    }

    public void EndNode()
    {
        CheckOpen();
        if (depth == 0) throw Bad("unmatched DTB end node");
        Word(structure, 2);
        depth--;
        nodeProperties.Pop();
        nodeChildren.Pop();
    }

    public byte[] Finish()
    {
        CheckOpen();
        if (!rootStarted || depth != 0) throw Bad("unclosed DTB node");
        Word(structure, 9);
        finished = true;
        var structSize = checked((uint)structure.Length);
        var stringSize = checked((uint)strings.Length);
        const uint reserveOffset = 40;
        const uint structOffset = reserveOffset + 16;
        var stringsOffset = checked(structOffset + structSize);
        var total = checked((stringsOffset + stringSize + 3u) & ~3u);
        var output = new byte[checked((int)total)];
        var header = output.AsSpan();
        BinaryPrimitives.WriteUInt32BigEndian(header[0..4], Magic);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..8], total);
        BinaryPrimitives.WriteUInt32BigEndian(header[8..12], structOffset);
        BinaryPrimitives.WriteUInt32BigEndian(header[12..16], stringsOffset);
        BinaryPrimitives.WriteUInt32BigEndian(header[16..20], reserveOffset);
        BinaryPrimitives.WriteUInt32BigEndian(header[20..24], 17);
        BinaryPrimitives.WriteUInt32BigEndian(header[24..28], 16);
        BinaryPrimitives.WriteUInt32BigEndian(header[28..32], 0);
        BinaryPrimitives.WriteUInt32BigEndian(header[32..36], stringSize);
        BinaryPrimitives.WriteUInt32BigEndian(header[36..40], structSize);
        structure.ToArray().CopyTo(output, checked((int)structOffset));
        strings.ToArray().CopyTo(output, checked((int)stringsOffset));
        return output;
    }

    private static void Word(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void Pad(Stream stream)
    {
        while ((stream.Position & 3) != 0) stream.WriteByte(0);
    }

    private void CheckOpen()
    {
        if (finished) throw Bad("DTB writer already finished");
    }

    private static InvalidDataException Bad(string reason) =>
        new($"OSCFG_TOPOLOGY: {reason}");
}
