using System.Buffers;
using InfiniteGPU.Compute.Operators;
using F = InfiniteGPU.Compute.Operators.TextFunction;

namespace InfiniteGPU.Runtime;

public static partial class TextMath
{
    private static readonly SearchValues<char> LineEnds = SearchValues.Create("\n\r\v\f\u001c\u001d\u001e");

    private static TextValue Sequence(TextFunction operation, ReadOnlySpan<TextValue> args)
    {
        var items = args[0].Items;
        switch (operation)
        {
            case F.Any:
                return new(items.Any(static x => x.Length != 0));
            case F.Contains:
            case F.IndexOf:
                int index = items.IndexOf(args[1].Text);
                if (operation == F.Contains) return new(index >= 0);
                return index >= 0 ? new((long)index) : throw Unsupported();
            case F.CountItem:
                string term = args[1].Text;
                long count = 0;
                foreach (string item in items)
                    if (item == term) count++;
                return new(count);
            case F.SequenceEqual:
            case F.SequenceNotEqual:
                if (args[1].Kind != TextValueKind.List) throw Unsupported();
                return new(items.AsSpan().SequenceEqual(args[1].Items.AsSpan()) == (operation == F.SequenceEqual));
            case F.Sort:
                return new(items.Sort(StringComparer.Ordinal));
            default: throw Unsupported();
        }
    }

    private static TextValue Join(string separator, TextValue items)
    {
        if (items.Kind != TextValueKind.List) throw Unsupported();
        var values = items.Items;
        int length = separator.Length * Math.Max(0, values.Length - 1);
        foreach (string item in values)
            if ((length += item.Length) > TextValue.MaximumCharacters) throw Unsupported();
        return new(string.Join(separator, values.AsSpan()));
    }

    private static TextValue Partition(string s, string term, bool reverse)
    {
        if (term.Length == 0) throw Unsupported();
        int at = reverse ? s.LastIndexOf(term, StringComparison.Ordinal) : s.IndexOf(term, StringComparison.Ordinal);
        if (at < 0)
            return reverse ? new([string.Empty, string.Empty, s], tuple: true) :
                new([s, string.Empty, string.Empty], tuple: true);
        return new([s[..at], term, s[(at + term.Length)..]], tuple: true);
    }

    private static TextValue Split(string s, TextValue term, long maximum, bool reverse)
    {
        if (term.Kind == TextValueKind.None && !reverse)
        {
            // The pinned overload ignores max when the optional separator is absent.
            var words = s.Split((char[]?)null, TextValue.MaximumItems + 1, StringSplitOptions.RemoveEmptyEntries);
            return new([.. words]);
        }

        string separator = term.Text;
        if (separator.Length == 0) throw Unsupported();
        var values = new List<string>();
        int start = 0, end = s.Length;
        while (maximum != 0)
        {
            var rest = s.AsSpan(start, end - start);
            int position = reverse ? rest.LastIndexOf(separator, StringComparison.Ordinal) :
                rest.IndexOf(separator, StringComparison.Ordinal);
            if (position < 0) break;
            if (values.Count >= TextValue.MaximumItems - 1) throw Unsupported();
            position += start;
            if (reverse)
            {
                values.Add(s[(position + separator.Length)..end]);
                end = position;
            }
            else
            {
                values.Add(s[start..position]);
                start = position + separator.Length;
            }
            if (maximum > 0) maximum--;
        }
        values.Add(s[start..end]);
        if (reverse) values.Reverse();
        return new([.. values]);
    }

    private static TextValue Lines(string s, bool keepEnds)
    {
        var lines = new List<string>();
        int start = 0;
        while (start < s.Length)
        {
            int stop = s.AsSpan(start).IndexOfAny(LineEnds);
            if (stop < 0)
            {
                lines.Add(s[start..]);
                break;
            }
            if (lines.Count > TextValue.MaximumItems - (keepEnds ? 2 : 1)) throw Unsupported();
            stop += start;
            lines.Add(s[start..stop]);
            if (keepEnds) lines.Add(s[stop].ToString());
            start = stop + 1;
        }
        return new([.. lines]);
    }
}
