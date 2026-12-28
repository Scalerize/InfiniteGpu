using System.Text;
using InfiniteGPU.Compute.Operators;
using F = InfiniteGPU.Compute.Operators.TextFunction;

namespace InfiniteGPU.Runtime;

public static partial class TextMath
{
    private static bool Test(TextFunction operation, string s)
    {
        if (operation == F.IsPrintable) return !s.AsSpan().ContainsAnyExceptInRange(' ', '~');
        if (s.Length == 0) return false;
        if (operation is F.IsDecimal or F.IsDigit or F.IsNumeric)
            return !s.AsSpan().ContainsAnyExceptInRange('0', '9');
        if (operation == F.IsIdentifier && char.IsAsciiDigit(s[0])) return false;
        bool previousLetter = false, found = false;
        foreach (char c in s)
        {
            bool letter = char.IsAsciiLetter(c);
            if (!(operation switch
                {
                    F.IsIdentifier or F.IsAlphaNumeric => char.IsAsciiLetterOrDigit(c),
                    F.IsAlpha => letter,
                    F.IsSpace => char.IsWhiteSpace(c),
                    F.IsLower => !char.IsAsciiLetterUpper(c),
                    F.IsUpper => !char.IsAsciiLetterLower(c),
                    F.IsTitle => !letter || previousLetter == char.IsAsciiLetterLower(c),
                    _ => throw Unsupported()
                })) return false;
            previousLetter = letter;
            found |= letter;
        }
        return found || operation is not (F.IsLower or F.IsUpper or F.IsTitle);
    }

    private static string ChangeCase(TextFunction operation, string s) =>
        string.Create(s.Length, (operation, s), static (span, state) =>
        {
            for (int i = 0; i < state.s.Length; i++)
            {
                char c = state.s[i];
                bool upper = state.operation switch
                {
                    F.Capitalize => i == 0,
                    F.Title => i == 0 || !char.IsAsciiLetter(state.s[i - 1]),
                    _ => char.IsAsciiLetterLower(c)
                };
                span[i] = upper ? char.ToUpperInvariant(c) : char.ToLowerInvariant(c);
            }
        });

    private static string Pad(TextFunction operation, string s, ReadOnlySpan<TextValue> args)
    {
        long width = args[1].Integer;
        if (width is < 0 or > TextValue.MaximumCharacters) throw Unsupported();
        string fill = operation == F.ZeroFill ? "0" : args[2].Text;
        if (fill.Length != 1) throw Unsupported();
        int padding = (int)width - s.Length;
        if (padding <= 0) return s;
        if (operation == F.PadRight) return s.PadRight((int)width, fill[0]);
        if (operation != F.Center) return s.PadLeft((int)width, fill[0]);
        int left = (padding + ((int)width & 1)) / 2;
        return string.Create((int)width, (s, left, c: fill[0]), static (span, state) =>
        {
            span[..state.left].Fill(state.c);
            state.s.AsSpan().CopyTo(span[state.left..]);
            span[(state.left + state.s.Length)..].Fill(state.c);
        });
    }

    private static string Expand(string s, long tabSize)
    {
        if (!s.Contains('\t')) return s;
        if (tabSize <= 0) return s.Replace("\t", string.Empty, StringComparison.Ordinal);
        if (tabSize > TextValue.MaximumCharacters) throw Unsupported();
        int size = (int)tabSize;
        int length = 0;
        foreach (char c in s)
        {
            length += c == '\t' ? size - length % size : 1;
            if (length > TextValue.MaximumCharacters) throw Unsupported();
        }
        return string.Create(length, (s, size), static (span, state) =>
        {
            int offset = 0;
            foreach (char c in state.s)
            {
                if (c != '\t') span[offset++] = c;
                else
                {
                    int width = state.size - offset % state.size;
                    span.Slice(offset, width).Fill(' ');
                    offset += width;
                }
            }
        });
    }

    private static string Slice(string s, TextValue start, TextValue end, long step)
    {
        var slice = ValueSlice.Create(s.Length, start.Kind == TextValueKind.None ? null : start.Integer,
            end.Kind == TextValueKind.None ? null : end.Integer, step);
        if (slice.Length == 0) return string.Empty;
        return slice.Stride == 1 ? s.Substring(slice.Start, slice.Length) :
            string.Create(slice.Length, (s, slice), static (span, state) =>
            {
                for (int i = 0; i < span.Length; i++) span[i] = state.s[state.slice.At(i)];
            });
    }

    private static TextValue Search(TextFunction operation, string s, string term, long start, long end)
    {
        if (term.Length == 0) throw Unsupported();
        if (start < 0) start += s.Length;
        // ATen uses -1 for the end of the string in search operations.
        if (end < 0) end += s.Length + 1;
        int offset = (int)Math.Clamp(start, 0, s.Length);
        int stop = (int)Math.Clamp(end, 0, s.Length);
        if (operation == F.Count)
        {
            int count = 0;
            while (offset < stop)
            {
                int next = s.IndexOf(term, offset, StringComparison.Ordinal);
                if (next < 0 || next >= stop) break;
                count++;
                offset = next + term.Length;
            }
            return new((long)count);
        }
        var part = s.AsSpan(offset, Math.Max(0, stop - offset));
        if (operation is F.StartsWith or F.EndsWith)
        {
            if (start > s.Length || stop < offset) throw Unsupported();
            return new(operation == F.StartsWith ? part.StartsWith(term, StringComparison.Ordinal) :
                part.EndsWith(term, StringComparison.Ordinal));
        }
        int pos = operation is F.ReverseFind or F.ReverseIndex ? part.LastIndexOf(term, StringComparison.Ordinal) :
            part.IndexOf(term, StringComparison.Ordinal);
        if (pos < 0 && operation is F.Index or F.ReverseIndex) throw Unsupported();
        return new((long)(pos < 0 ? -1 : pos + offset));
    }

    private static string Replace(string s, string term, string replacement, long maximum)
    {
        if (term.Length == 0) throw Unsupported();
        if (maximum == 0 || term == replacement) return s;
        int start = 0;
        StringBuilder? result = null;
        while (maximum != 0)
        {
            int at = s.IndexOf(term, start, StringComparison.Ordinal);
            if (at < 0) break;
            result ??= new StringBuilder(s.Length);
            if (result.Length + at - start + replacement.Length > TextValue.MaximumCharacters) throw Unsupported();
            result.Append(s, start, at - start).Append(replacement);
            start = at + term.Length;
            if (maximum > 0) maximum--;
        }
        if (result == null) return s;
        if (result.Length + s.Length - start > TextValue.MaximumCharacters) throw Unsupported();
        return result.Append(s.AsSpan(start)).ToString();
    }
}
