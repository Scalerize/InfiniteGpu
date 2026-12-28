using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using global::Onnx;
using Field = global::Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class CategoricalGraph
{
    private static AttributeProto? Attribute(NodeProto node, string key) =>
        node.Attribute.FirstOrDefault(a => a.Name == key);

    private static string Read(ByteString label)
    {
        if (label.Length > MaximumText) throw OnnxEnvelope.Limits();
        foreach (byte value in label.Span)
            if (value is < 32 or > 126) throw Unsupported();
        return label.ToString(Encoding.ASCII);
    }

    private static string StringAttribute(NodeProto node, string key, string fallback) => Attribute(node, key) switch
    {
        null => fallback,
        { Type: Field.String, HasS: true } field => Read(field.S),
        _ => throw OnnxFields.Malformed()
    };

    private static long Number(NodeProto node, string key, long fallback) => Attribute(node, key) switch
    {
        null => fallback,
        { Type: Field.Int, HasI: true } field => field.I,
        _ => throw OnnxFields.Malformed()
    };

    private static (long[] Codes, string[] Labels) Dictionary(NodeProto node)
    {
        bool indexed = node.OpType == "LabelEncoder";
        if (Attribute(node, indexed ? "classes_strings" : "cats_strings") is not
            { Type: Field.Strings, Strings.Count: > 0 and <= MaximumKeys } labels) throw Unsupported();
        string[] words = labels.Strings.Select(Read).ToArray();
        long[] codes;
        if (indexed)
            codes = Enumerable.Range(0, words.Length).Select(i => (long)i).ToArray();
        else if (Attribute(node, "cats_int64s") is { Type: Field.Ints } values && values.Ints.Count == words.Length)
            codes = values.Ints.ToArray();
        else throw OnnxFields.Malformed();
        if (codes.Distinct().Count() != codes.Length || words.Distinct(StringComparer.Ordinal).Count() != codes.Length)
            throw Unsupported();
        return (codes, words);
    }

    private void Transform(NodeProto node, Table source)
    {
        string output = node.Output[0];
        switch (node.Domain, node.OpType)
        {
            case (OnnxOperations.EstimatorDomain, "CategoryMapper" or "LabelEncoder") when
                node.OpType == "CategoryMapper" || _versions[node.Domain] == 1:
                if (Attribute(node, "default_string") != null || source.Shape.Length > 2) throw Unsupported();
                var (codes, labels) = Dictionary(node);
                var other = Number(node, "default_int64", -1);
                var map = labels.Zip(codes).ToDictionary(p => p.First, p => p.Second, StringComparer.Ordinal);
                Select(source, output, s => map.GetValueOrDefault(s, other));
                return;

            case ("", "StringNormalizer"):
                if (source.Shape is not ([_] or [1, _]) || Attribute(node, "stopwords") != null ||
                    Number(node, "is_case_sensitive", 0) is not (0 or 1) ||
                    StringAttribute(node, "locale", "") != "C") throw Unsupported();
                var action = StringAttribute(node, "case_change_action", "NONE");
                var function = action switch
                {
                    "UPPER" => TextFunction.Upper,
                    "LOWER" => TextFunction.Lower,
                    "NONE" => (TextFunction?)null,
                    _ => throw OnnxFields.Malformed()
                };
                Keep(output, function is { } change ? source with
                {
                    Rows = source.Rows.Select(row => row.Select(s => TextMath.Evaluate(change, [new(s)]).Text).ToArray()).ToArray()
                } : source);
                return;

            case ("", "StringConcat"):
                var right = _text[node.Input[1]];
                if (source.Input != right.Input || source.Parts != right.Parts ||
                    !source.Keys.SequenceEqual(right.Keys) || !source.Shape.SequenceEqual(right.Shape))
                    throw Unsupported();
                Keep(output, source with
                {
                    Rows = source.Rows.Zip(right.Rows, (a, b) => a.Zip(b, (x, y) =>
                        TextMath.Evaluate(TextFunction.Concat, [new(x), new(y)]).Text).ToArray()).ToArray()
                });
                return;

            case ("", "StringSplit"):
                string delimiter = StringAttribute(node, "delimiter", "");
                long maximum = Number(node, "maxsplit", -1);
                if (source.Parts || delimiter.Length == 0 || maximum is < -1 or >= MaximumParts ||
                    Attribute(node, "maxsplit") != null && maximum < 0) throw Unsupported();
                var parts = source.Rows.Select(row => TextMath.Evaluate(TextFunction.Split,
                    [new(row[0]), new(delimiter), new(maximum)]).Items.ToArray()).ToArray();
                // When every mapped label has the same width, no data-dependent padding or
                // size information is required, even if an input contains only unknown keys.
                Keep(output, source with { Rows = parts, Parts = true });
                Count(source.Input, node.Output[1], parts[0].Length);
                return;

            case ("", "RegexFullMatch"):
                var pattern = StringAttribute(node, "pattern", "");
                var match = FullMatch(pattern);
                Select(source, output, s => match.IsMatch(s) ? 1 : 0, boolean: true);
                return;
            default: throw Unsupported();
        }
    }

    // Only the intersection of ASCII RE2 and the non-backtracking .NET engine is accepted.
    // No character escapes, groups, inline options, alternation, anchors or nested quantifiers.
    private static Regex FullMatch(string pattern)
    {
        if (pattern.Length is < 1 or > 96) throw Unsupported();
        bool atom = false;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_' or '.') atom = true;
            else if (c == '[' && i + 4 < pattern.Length && pattern.Substring(i, 5) is "[a-z]" or "[A-Z]" or "[0-9]")
            {
                i += 4;
                atom = true;
            }
            else if (atom && c is '*' or '+' or '?') atom = false;
            else throw Unsupported();
        }
        return new(@"\A(?:" + pattern + @")\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking,
            TimeSpan.FromMilliseconds(100));
    }
}
