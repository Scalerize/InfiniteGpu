using System.Globalization;
using System.Text;
using InfiniteGPU.Compute.Operators;
using F = InfiniteGPU.Compute.Operators.TextFunction;

namespace InfiniteGPU.Runtime;

public static partial class TextMath
{
    private static TextValue Radix(TextFunction operation, long number)
    {
        (int bits, char prefix) = operation switch
        {
            F.Binary => (1, 'b'),
            F.Octal => (3, 'o'),
            F.Hexadecimal => (4, 'x'),
            _ => throw Unsupported()
        };
        ulong magnitude = number < 0 ? (ulong)(-(number + 1)) + 1 : (ulong)number;
        Span<char> buffer = stackalloc char[67];
        int offset = buffer.Length;
        ulong mask = (1UL << bits) - 1;
        do
        {
            buffer[--offset] = "0123456789abcdef"[(int)(magnitude & mask)];
            magnitude >>= bits;
        }
        while (magnitude != 0);
        buffer[--offset] = prefix;
        buffer[--offset] = '0';
        if (number < 0) buffer[--offset] = '-';
        return new(buffer[offset..].ToString());
    }

    private static TextValue Format(TextFunction op, ReadOnlySpan<TextValue> args)
    {
        bool percent = op == F.PercentFormat;
        if (args.Length is 0 or > 128 || percent && args.Length != 2) throw Unsupported();
        ReadOnlySpan<char> rest = args[0].Text;
        int next = 1;
        var output = new StringBuilder(rest.Length);
        while (true)
        {
            int at = percent ? rest.IndexOf('%') : rest.IndexOf("{}", StringComparison.Ordinal);
            if (at < 0) break;
            if (rest.Length - at < 2) throw Unsupported();
            Add(rest[..at]);
            char key = percent ? rest[at + 1] : 's';
            rest = rest[(at + 2)..];
            if (key == '%')
            {
                Add("%");
                continue;
            }

            if (next >= args.Length) throw Unsupported();
            var value = args[next++];
            string text = (key, value.Kind) switch
            {
                ('s', TextValueKind.String) => value.Text,
                ('c', TextValueKind.String) when value.Text.Length == 1 => value.Text,
                ('c', TextValueKind.Integer) when value.Integer is > 0 and <= 127 => ((char)value.Integer).ToString(),
                ('s' or 'd' or 'i', TextValueKind.Integer) => value.Integer.ToString(CultureInfo.InvariantCulture),
                _ => throw Unsupported()
            };
            Add(text);
        }
        if (percent && next != args.Length) throw Unsupported();
        Add(rest);
        return new(output.ToString());

        void Add(ReadOnlySpan<char> text)
        {
            if (text.Length > TextValue.MaximumCharacters - output.Length) throw Unsupported();
            output.Append(text);
        }
    }
}
