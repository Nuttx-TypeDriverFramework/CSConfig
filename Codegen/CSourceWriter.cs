using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace CSConfig.Codegen;

public sealed class CSourceWriter
{
    public const int DefaultMaxLineLength = 120;

    private readonly StringBuilder sb = new();
    private int indentLevel;

    public int IndentLevel => indentLevel;
    public int Length => sb.Length;

    public void Line() => sb.Append('\n');

    public void Line(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 0)
        {
            AppendIndent();
            sb.Append(text);
        }
        sb.Append('\n');
    }

    public void Line([InterpolatedStringHandlerArgument("")] ref InvariantHandler text)
    {
        sb.Append('\n');
    }

    public void Raw(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        sb.Append(text);
    }

    public void SectionBanner(int number, string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        sb.Append(string.Create(CultureInfo.InvariantCulture, $"/* === {number}. {title} === */\n\n"));
    }

    public void PushIndent() => indentLevel++;

    public void PopIndent() => indentLevel = Math.Max(0, indentLevel - 1);

    public void WriteMacroCallWrapped(
        string macro,
        IReadOnlyList<string> args,
        string suffix = ",",
        int maxCols = DefaultMaxLineLength)
    {
        ArgumentNullException.ThrowIfNull(macro);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(suffix);
        if (maxCols <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCols), "Maximum column width must be positive.");

        int baseIndent = indentLevel * 2;
        int singleLineLen = baseIndent + macro.Length + 2 + suffix.Length;
        for (int i = 0; i < args.Count; i++)
        {
            if (i > 0)
                singleLineLen += 2;
            singleLineLen += args[i].Length;
        }

        if (args.Count <= 1 || singleLineLen <= maxCols)
        {
            if (baseIndent > 0)
                sb.Append(' ', baseIndent);
            sb.Append(macro);
            sb.Append('(');
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0)
                    sb.Append(", ");
                sb.Append(args[i]);
            }
            sb.Append(')');
            sb.Append(suffix);
            sb.Append('\n');
            return;
        }

        int alignedIndent = baseIndent + macro.Length + 1;
        int contIndent = alignedIndent;
        for (int i = 1; i < args.Count; i++)
        {
            int tailLen = i == args.Count - 1 ? 1 + suffix.Length : 1;
            if (alignedIndent + args[i].Length + tailLen > maxCols)
            {
                contIndent = baseIndent + 4;
                break;
            }
        }

        if (baseIndent > 0)
            sb.Append(' ', baseIndent);
        sb.Append(macro);
        sb.Append('(');
        sb.Append(args[0]);
        int currentCol = baseIndent + macro.Length + 1 + args[0].Length;

        for (int i = 1; i < args.Count; i++)
        {
            bool isLast = i == args.Count - 1;
            int tailLen = isLast ? 1 + suffix.Length : 1;
            if (currentCol + 2 + args[i].Length + tailLen <= maxCols)
            {
                sb.Append(", ");
                sb.Append(args[i]);
                currentCol += 2 + args[i].Length;
            }
            else
            {
                sb.Append(",\n");
                sb.Append(' ', contIndent);
                sb.Append(args[i]);
                currentCol = contIndent + args[i].Length;
            }
        }

        sb.Append(')');
        sb.Append(suffix);
        sb.Append('\n');
    }

    public void AppendHexBytes(ReadOnlySpan<byte> data, int bytesPerLine = 16, string lineSuffix = "")
    {
        string indent = indentLevel > 0 ? new string(' ', indentLevel * 2) : string.Empty;
        CValueEmitter.AppendHexByteRows(sb, data, bytesPerLine, indent, lineSuffix);
    }

    public override string ToString() => sb.ToString();

    private void AppendIndent()
    {
        if (indentLevel > 0)
            sb.Append(' ', indentLevel * 2);
    }

    [InterpolatedStringHandler]
    public ref struct InvariantHandler
    {
        private readonly StringBuilder sb;
        private readonly int indentSpaces;
        private bool wroteIndent;

        public InvariantHandler(int literalLength, int formattedCount, CSourceWriter writer)
        {
            _ = literalLength;
            _ = formattedCount;
            sb = writer.sb;
            indentSpaces = writer.indentLevel * 2;
            wroteIndent = false;
        }

        private void EnsureIndent()
        {
            if (!wroteIndent && indentSpaces > 0)
            {
                sb.Append(' ', indentSpaces);
                wroteIndent = true;
            }
        }

        private void AppendAligned(scoped ReadOnlySpan<char> text, int alignment)
        {
            if (alignment == 0)
            {
                if (!text.IsEmpty)
                {
                    EnsureIndent();
                    sb.Append(text);
                }
                return;
            }

            bool leftAlign = alignment < 0;
            long width = leftAlign ? -(long)alignment : alignment;
            int pad = width > text.Length ? checked((int)(width - text.Length)) : 0;
            if (text.IsEmpty && pad == 0)
                return;

            EnsureIndent();
            if (!leftAlign && pad > 0)
                sb.Append(' ', pad);
            if (!text.IsEmpty)
                sb.Append(text);
            if (leftAlign && pad > 0)
                sb.Append(' ', pad);
        }

        public void AppendLiteral(string s)
        {
            if (s.Length == 0)
                return;
            EnsureIndent();
            sb.Append(s);
        }

        public void AppendFormatted(string? value)
        {
            if (string.IsNullOrEmpty(value))
                return;
            EnsureIndent();
            sb.Append(value);
        }

        public void AppendFormatted(string? value, int alignment) =>
            AppendAligned(value.AsSpan(), alignment);

        public void AppendFormatted(scoped ReadOnlySpan<char> value)
        {
            if (value.IsEmpty)
                return;
            EnsureIndent();
            sb.Append(value);
        }

        public void AppendFormatted(scoped ReadOnlySpan<char> value, int alignment) =>
            AppendAligned(value, alignment);

        public void AppendFormatted<T>(T value) =>
            AppendFormatted(value, alignment: 0, format: null);

        public void AppendFormatted<T>(T value, string? format) =>
            AppendFormatted(value, alignment: 0, format);

        public void AppendFormatted<T>(T value, int alignment) =>
            AppendFormatted(value, alignment, format: null);

        public void AppendFormatted<T>(T value, int alignment, string? format)
        {
            if (value is ISpanFormattable sf)
            {
                Span<char> buf = stackalloc char[64];
                if (sf.TryFormat(buf, out int written, format, CultureInfo.InvariantCulture))
                {
                    AppendAligned(buf[..written], alignment);
                    return;
                }
            }

            string? text = value is IFormattable f
                ? f.ToString(format, CultureInfo.InvariantCulture)
                : value?.ToString();
            AppendAligned(text.AsSpan(), alignment);
        }
    }
}
