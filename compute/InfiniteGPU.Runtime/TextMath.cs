using System.Globalization;
using InfiniteGPU.Compute.Operators;
using F = InfiniteGPU.Compute.Operators.TextFunction;

namespace InfiniteGPU.Runtime;

/// <summary>Pure operations over bounded model attributes. All comparisons are ordinal,
/// and none of these operations use the process locale or invoke an object conversion.</summary>
public static partial class TextMath
{
    public static TextValue Evaluate(TextFunction operation, ReadOnlySpan<TextValue> args)
    {
        if (operation is F.Format or F.PercentFormat) return Format(operation, args);
        if (args.Length != Arity(operation)) throw Unsupported();
        if (operation is F.Binary or F.Hexadecimal or F.Octal) return Radix(operation, args[0].Integer);
        if (operation == F.FormatInteger) return new(args[0].Integer.ToString(CultureInfo.InvariantCulture));
        if (operation == F.Character)
            return args[0].Integer is > 0 and <= 127 ? new(((char)args[0].Integer).ToString()) : throw Unsupported();
        if (args[0].Kind == TextValueKind.List) return Sequence(operation, args);

        string s = args[0].Text;
        return operation switch
        {
            F.ParseInteger => new(long.TryParse(s, NumberStyles.AllowLeadingWhite | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out long i) ? i : throw Unsupported()),
            F.ParseReal => ParseReal(s),
            F.Length => new((long)s.Length),
            F.Code when s.Length == 1 => new((long)s[0]),
            F.CharacterAt => new(s[Index(args[1].Integer, s.Length)].ToString()),
            F.Concat => s.Length <= TextValue.MaximumCharacters - args[1].Text.Length
                ? new(string.Concat(s, args[1].Text)) : throw Unsupported(),
            F.Less => new(string.CompareOrdinal(s, args[1].Text) < 0),
            F.LessOrEqual => new(string.CompareOrdinal(s, args[1].Text) <= 0),
            F.Greater => new(string.CompareOrdinal(s, args[1].Text) > 0),
            F.GreaterOrEqual => new(string.CompareOrdinal(s, args[1].Text) >= 0),
            F.Equal => new(s == args[1].Text),
            F.NotEqual => new(s != args[1].Text),
            F.IsAlphaNumeric or F.IsAlpha or F.IsDecimal or F.IsDigit or F.IsIdentifier or F.IsLower or
                F.IsNumeric or F.IsPrintable or F.IsSpace or F.IsTitle or F.IsUpper => new(Test(operation, s)),
            F.Lower => new(s.ToLowerInvariant()),
            F.Upper => new(s.ToUpperInvariant()),
            F.SwapCase or F.Title or F.Capitalize => new(ChangeCase(operation, s)),
            F.Trim or F.TrimStart or F.TrimEnd when args[1].Text.Length == 0 => args[0],
            F.Trim => new(s.AsSpan().Trim(args[1].Text.AsSpan()).ToString()),
            F.TrimStart => new(s.AsSpan().TrimStart(args[1].Text.AsSpan()).ToString()),
            F.TrimEnd => new(s.AsSpan().TrimEnd(args[1].Text.AsSpan()).ToString()),
            F.PadLeft or F.PadRight or F.Center or F.ZeroFill => new(Pad(operation, s, args)),
            F.ExpandTabs => new(Expand(s, args[1].Integer)),
            F.Slice => new(Slice(s, args[1], args[2], args[3].Integer)),
            F.StartsWith or F.EndsWith or F.Count or F.Find or F.ReverseFind or F.Index or F.ReverseIndex =>
                Search(operation, s, args[1].Text, args[2].Integer, args[3].Integer),
            F.Replace => new(Replace(s, args[1].Text, args[2].Text, args[3].Integer)),
            F.Partition or F.ReversePartition => Partition(s, args[1].Text, operation == F.ReversePartition),
            F.Characters when s.Length <= TextValue.MaximumItems =>
                new([.. s.Select(static c => c.ToString())]),
            F.Join => Join(s, args[1]),
            F.Split or F.ReverseSplit => Split(s, args[1], args[2].Integer, operation == F.ReverseSplit),
            F.SplitLines => Lines(s, args[1].Boolean),
            _ => throw Unsupported()
        };
    }

    private static int Arity(TextFunction operation) => operation switch
    {
        F.Less or F.LessOrEqual or F.Equal or F.NotEqual or F.Greater or F.GreaterOrEqual or F.Concat or
            F.CharacterAt or F.ZeroFill or F.Trim or F.TrimStart or F.TrimEnd or F.ExpandTabs or F.Partition or
            F.ReversePartition or F.SplitLines or F.Join or F.Contains or F.CountItem or F.SequenceEqual or
            F.SequenceNotEqual or F.IndexOf => 2,
        F.Center or F.PadLeft or F.PadRight or F.Split or F.ReverseSplit => 3,
        F.Slice or F.Count or F.StartsWith or F.EndsWith or F.Find or F.ReverseFind or F.Index or
            F.ReverseIndex or F.Replace => 4,
        _ => 1
    };

    private static TextValue ParseReal(string s)
    {
        if (!double.TryParse(s, NumberStyles.Float & ~NumberStyles.AllowTrailingWhite,
                CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value) || double.IsSubnormal(value))
            throw Unsupported();
        if (value == 0 && s.AsSpan().IndexOfAnyInRange('1', '9') >= 0 && s.AsSpan().IndexOfAny('e', 'E') >= 0)
            throw Unsupported();
        return new(value);
    }

    private static int Index(long index, int length)
    {
        if (index < 0) index += length;
        return index >= 0 && index < length ? (int)index : throw Unsupported();
    }

    private static NotSupportedException Unsupported() => new("Unsupported model text expression.");
}
