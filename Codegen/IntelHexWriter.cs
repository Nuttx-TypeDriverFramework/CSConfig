using System.Globalization;
using System.Text;

namespace CSConfig.Codegen;

public static class IntelHexWriter
{
    public static string Format(uint baseAddress, ReadOnlySpan<byte> data) =>
        Format((ulong)baseAddress, data);

    public static string Format(ulong baseAddress, ReadOnlySpan<byte> data)
    {
        if (baseAddress > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(baseAddress), "32-bit Intel HEX base address must fit within uint32.");
        if (baseAddress + (ulong)data.Length > 0x1_0000_0000UL)
            throw new ArgumentOutOfRangeException(nameof(data), "Data range exceeds 32-bit Intel HEX address space (4 GiB).");

        var sb = new StringBuilder(data.Length * 3 + 32);
        uint startAddress = (uint)baseAddress;
        uint? currentUpper = null;
        int offset = 0;

        while (offset < data.Length)
        {
            uint addr = startAddress + (uint)offset;
            uint upper = addr >> 16;
            if (currentUpper != upper)
            {
                AppendExtendedLinearAddress(sb, upper);
                currentUpper = upper;
            }

            uint low = addr & 0xFFFFu;
            int maxInSegment = (int)(0x10000u - low);
            int chunkLen = Math.Min(16, Math.Min(data.Length - offset, maxInSegment));
            AppendDataRecord(sb, (ushort)low, data.Slice(offset, chunkLen));
            offset += chunkLen;
        }

        sb.Append(":00000001FF\n");
        return sb.ToString();
    }

    private static void AppendExtendedLinearAddress(StringBuilder sb, uint upper16)
    {
        byte hi = (byte)((upper16 >> 8) & 0xFFu);
        byte lo = (byte)(upper16 & 0xFFu);
        byte checksum = unchecked((byte)-(0x02 + 0x00 + 0x00 + 0x04 + hi + lo));
        sb.Append(string.Create(CultureInfo.InvariantCulture, $":02000004{upper16:X4}{checksum:X2}\n"));
    }

    private static void AppendDataRecord(StringBuilder sb, ushort offset16, ReadOnlySpan<byte> chunk)
    {
        byte len = (byte)chunk.Length;
        byte addrHi = (byte)((offset16 >> 8) & 0xFF);
        byte addrLo = (byte)(offset16 & 0xFF);
        int sum = len + addrHi + addrLo; // record type = 0x00
        sb.Append(string.Create(CultureInfo.InvariantCulture, $":{len:X2}{offset16:X4}00"));
        foreach (byte b in chunk)
        {
            sum += b;
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"{b:X2}"));
        }
        byte checksum = unchecked((byte)-sum);
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"{checksum:X2}\n"));
    }
}
