using System.Collections.Immutable;
using System.Text;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Value operations on model attributes, separate from tensor computation.</summary>
public enum TextFunction
{
    ParseReal, ParseInteger, FormatInteger, Character, Code, Length,
    CharacterAt, Concat, Less, LessOrEqual, Equal, GreaterOrEqual,
    Greater, NotEqual, IsAlphaNumeric, IsAlpha, IsDecimal, IsDigit,
    IsIdentifier, IsLower, IsNumeric, IsPrintable, IsSpace, IsTitle,
    IsUpper, Lower, Upper, SwapCase, Title, Capitalize,
    Center, PadRight, PadLeft, ZeroFill, Trim, TrimStart,
    TrimEnd, ExpandTabs, Slice, Count, StartsWith, EndsWith,
    Find, ReverseFind, Index, ReverseIndex, Replace, Partition,
    ReversePartition, Characters, Split, ReverseSplit, SplitLines, Join,
    Contains, Any, CountItem, SequenceEqual, SequenceNotEqual, IndexOf,
    Sort, Binary, Hexadecimal, Octal, Format, PercentFormat
}

public enum TextValueKind { None, String, Boolean, Integer, Real, List, Tuple }

/// <summary>Strings in these control expressions have the same indices in UTF-8 and UTF-16.
/// The pinned byte-oriented source operators do not define a Unicode case mapping.</summary>
public readonly struct TextValue
{
    public const int MaximumCharacters = 65536;
    public const int MaximumItems = 1024;
    private readonly string? _text;
    private readonly long _integer;
    private readonly double _real;
    private readonly ImmutableArray<string> _items;

    public TextValueKind Kind { get; }
    public string Text => Kind == TextValueKind.String ? _text! : throw Unsupported();
    public bool Boolean => Kind == TextValueKind.Boolean ? _integer != 0 : throw Unsupported();
    public long Integer => Kind == TextValueKind.Integer ? _integer : throw Unsupported();
    public double Real => Kind == TextValueKind.Real ? _real : throw Unsupported();
    public ImmutableArray<string> Items => Kind is TextValueKind.List or TextValueKind.Tuple ? _items : throw Unsupported();

    public TextValue(string text)
    {
        Validate(text);
        Kind = TextValueKind.String;
        _text = text;
    }

    public TextValue(long number) => (Kind, _integer) = (TextValueKind.Integer, number);
    public TextValue(double number) => (Kind, _real) = (TextValueKind.Real, number);
    public TextValue(bool flag) => (Kind, _integer) = (TextValueKind.Boolean, flag ? 1 : 0);

    public TextValue(ImmutableArray<string> items, bool tuple = false)
    {
        if (items.IsDefault || items.Length > MaximumItems || tuple && items.Length != 3) throw Unsupported();
        int remaining = MaximumCharacters;
        foreach (string item in items)
        {
            Validate(item);
            if ((remaining -= item.Length) < 0) throw Unsupported();
        }
        Kind = tuple ? TextValueKind.Tuple : TextValueKind.List;
        _items = items;
    }

    private static void Validate(string value)
    {
        if (value is null || value.Length > MaximumCharacters || !Ascii.IsValid(value) || value.Contains('\0'))
            throw Unsupported();
    }

    private static NotSupportedException Unsupported() => new("Unsupported text value for a model expression.");
}
