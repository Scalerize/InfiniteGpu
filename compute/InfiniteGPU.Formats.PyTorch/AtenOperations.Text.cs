using System.Collections.Frozen;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    private static readonly FrozenDictionary<(string Name, string Overload), TextFunction> TextFunctions =
        new Dictionary<(string, string), TextFunction>
        {
            [("Float", "str")] = TextFunction.ParseReal,
            [("Int", "str")] = TextFunction.ParseInteger,
            [("str", "")] = TextFunction.FormatInteger,
            [("bin", "")] = TextFunction.Binary,
            [("hex", "")] = TextFunction.Hexadecimal,
            [("oct", "")] = TextFunction.Octal,
            [("format", "")] = TextFunction.Format,
            [("percentFormat", "")] = TextFunction.PercentFormat,
            [("chr", "")] = TextFunction.Character,
            [("ord", "")] = TextFunction.Code,
            [("len", "str")] = TextFunction.Length,
            [("__getitem__", "str")] = TextFunction.CharacterAt,
            [("add", "str")] = TextFunction.Concat,
            [("lt", "str")] = TextFunction.Less,
            [("le", "str")] = TextFunction.LessOrEqual,
            [("eq", "str")] = TextFunction.Equal,
            [("ge", "str")] = TextFunction.GreaterOrEqual,
            [("gt", "str")] = TextFunction.Greater,
            [("ne", "str")] = TextFunction.NotEqual,
            [("isalnum", "")] = TextFunction.IsAlphaNumeric,
            [("isalpha", "")] = TextFunction.IsAlpha,
            [("isdecimal", "")] = TextFunction.IsDecimal,
            [("isdigit", "")] = TextFunction.IsDigit,
            [("isidentifier", "")] = TextFunction.IsIdentifier,
            [("islower", "")] = TextFunction.IsLower,
            [("isnumeric", "")] = TextFunction.IsNumeric,
            [("isprintable", "")] = TextFunction.IsPrintable,
            [("isspace", "")] = TextFunction.IsSpace,
            [("istitle", "")] = TextFunction.IsTitle,
            [("isupper", "")] = TextFunction.IsUpper,
            [("lower", "")] = TextFunction.Lower,
            [("upper", "")] = TextFunction.Upper,
            [("swapcase", "")] = TextFunction.SwapCase,
            [("title", "")] = TextFunction.Title,
            [("capitalize", "")] = TextFunction.Capitalize,
            [("center", "")] = TextFunction.Center,
            [("ljust", "")] = TextFunction.PadRight,
            [("rjust", "")] = TextFunction.PadLeft,
            [("zfill", "")] = TextFunction.ZeroFill,
            [("strip", "")] = TextFunction.Trim,
            [("lstrip", "")] = TextFunction.TrimStart,
            [("rstrip", "")] = TextFunction.TrimEnd,
            [("expandtabs", "")] = TextFunction.ExpandTabs,
            [("slice", "str")] = TextFunction.Slice,
            [("count", "")] = TextFunction.Count,
            [("startswith", "")] = TextFunction.StartsWith,
            [("endswith", "")] = TextFunction.EndsWith,
            [("find", "")] = TextFunction.Find,
            [("rfind", "")] = TextFunction.ReverseFind,
            [("index", "str")] = TextFunction.Index,
            [("rindex", "")] = TextFunction.ReverseIndex,
            [("replace", "")] = TextFunction.Replace,
            [("partition", "")] = TextFunction.Partition,
            [("rpartition", "")] = TextFunction.ReversePartition,
            [("list", "")] = TextFunction.Characters,
            [("split", "str")] = TextFunction.Split,
            [("rsplit", "")] = TextFunction.ReverseSplit,
            [("splitlines", "")] = TextFunction.SplitLines,
            [("join", "")] = TextFunction.Join,
            [("__contains__", "str_list")] = TextFunction.Contains,
            [("any", "str")] = TextFunction.Any,
            [("count", "str")] = TextFunction.CountItem,
            [("eq", "str_list")] = TextFunction.SequenceEqual,
            [("ne", "str_list")] = TextFunction.SequenceNotEqual,
            [("index", "list_str")] = TextFunction.IndexOf,
            [("sorted", "str")] = TextFunction.Sort,
        }.ToFrozenDictionary();

    public static IEnumerable<(string Name, string Overload)> TextSignatures => TextFunctions.Keys;

    public static TextFunction? TextKind(LibrarySchema schema)
    {
        if (schema is not { Dialect: "aten", Domain: "aten", Since: null, Deprecated: false, WritesState: false,
                Inputs.Length: 0, Attributes.Length: >= 1 and <= 4, Outputs.Length: 1 or 3 } ||
            !TextFunctions.TryGetValue((schema.Name, schema.Overload), out var function) ||
            !ReferenceEquals(schema, Resolve(schema.Name, schema.Overload))) return null;
        return function;
    }

    public static TextValue TextDefault(SchemaAttribute attribute)
    {
        if (!attribute.HasDefault || attribute.Required) throw UnsupportedText();
        return attribute switch
        {
            { Nullable: true, Default: "null" } => default,
            { Type: "str", Default: { } text } => new(text),
            { Type: "int" } when long.TryParse(attribute.Default, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out long value) => new(value),
            { Type: "bool" } when bool.TryParse(attribute.Default, out bool flag) => new(flag),
            _ => throw UnsupportedText()
        };
    }

    public static TextFunction BindText(LibrarySchema schema, ReadOnlySpan<TextValue> args)
    {
        if (TextKind(schema) is not { } function) throw UnsupportedText();
        if (function is TextFunction.Format or TextFunction.PercentFormat)
        {
            if (args.Length is 0 or > 128 || args[0].Kind != TextValueKind.String ||
                function == TextFunction.PercentFormat && args.Length != 2) throw UnsupportedText();
            foreach (var argument in args[1..])
                if (argument.Kind is not (TextValueKind.Integer or TextValueKind.String)) throw UnsupportedText();
            return function;
        }
        if (args.Length != schema.Attributes.Length) throw UnsupportedText();
        for (int i = 0; i < args.Length; i++)
        {
            var parameter = schema.Attributes[i];
            if (parameter.Position != i || parameter.KeywordOnly) throw UnsupportedText();
            if (args[i].Kind == TextValueKind.None && parameter.Nullable) continue;
            bool matched = parameter.Type switch
            {
                "str" or "Optional[str]" => args[i].Kind == TextValueKind.String,
                "List[str]" => args[i].Kind == TextValueKind.List,
                "int" or "Optional[int]" => args[i].Kind == TextValueKind.Integer,
                "bool" => args[i].Kind == TextValueKind.Boolean,
                "t" when function == TextFunction.FormatInteger => args[i].Kind == TextValueKind.Integer,
                _ => false
            };
            if (!matched) throw UnsupportedText();
        }
        return function;
    }

    private static NotSupportedException UnsupportedText() =>
        new("Expected an exact, primitive ATen text overload.");
}
