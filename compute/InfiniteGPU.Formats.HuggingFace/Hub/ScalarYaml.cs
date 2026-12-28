using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Two levels of named mappings and scalar values only. There are no tags, constructors,
/// sequences, anchors or interpolation engine. A single shape alias is checked by the field binder.</summary>
internal static class ScalarYaml
{
    internal static JsonObject Read(ReadOnlySpan<byte> content, CancellationToken ct)
    {
        if (content.StartsWith(Encoding.UTF8.Preamble)) content = content[Encoding.UTF8.Preamble.Length..];
        string source;
        try { source = new UTF8Encoding(false, true).GetString(content); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid UTF-8 model description.", ex); }

        var root = new JsonObject();
        JsonObject? group = null;
        int indentation = 0;
        foreach (var raw in source.AsSpan().EnumerateLines())
        {
            ct.ThrowIfCancellationRequested();
            if (raw.Contains('\t')) throw Invalid();
            var line = raw.TrimEnd(' ');
            if (line.IsEmpty || line.TrimStart(' ').StartsWith("#")) continue;
            int comment = line.IndexOf(" #");
            if (comment >= 0) line = line[..comment].TrimEnd(' ');
            int spaces = line.Length - line.TrimStart(' ').Length;
            if (spaces == 0)
            {
                if (group is { Count: 0 }) throw Invalid();
                group = null;
                indentation = 0;
            }
            else
            {
                if (group == null || indentation != 0 && spaces != indentation) throw Invalid();
                indentation = spaces;
                line = line[spaces..];
            }
            int split = line.IndexOf(':');
            if (split <= 0 || split + 1 < line.Length && line[split + 1] != ' ') throw Invalid();
            var key = line[..split];
            if (key.IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_0123456789") >= 0 ||
                char.IsAsciiDigit(key[0])) throw Invalid();
            var value = line[(split + 1)..].TrimStart(' ');
            var target = group ?? root;
            var name = key.ToString();
            if (target.ContainsKey(name)) throw Invalid();
            if (value.IsEmpty)
            {
                if (group != null) throw Invalid();
                target.Add(name, group = new JsonObject());
            }
            else
            {
                if (value[0] == '$' && (name != "in_channels" || !ReferenceEquals(target, root["backbone"])))
                    throw Invalid();
                target.Add(name, Scalar(value));
            }
        }
        if (root.Count == 0 || group is { Count: 0 }) throw Invalid();
        return root;
    }

    private static JsonValue Scalar(ReadOnlySpan<char> value)
    {
        if (value is "${tokenizer.num_channels}") return JsonValue.Create(value.ToString())!;
        if (value is "true" or "false") return JsonValue.Create(value is "true")!;
        bool quoted = value[0] is '"' or '\'';
        if (quoted)
        {
            if (value.Length < 3 || value[^1] != value[0]) throw Invalid();
            value = value[1..^1];
        }
        else if (char.IsAsciiDigit(value[0]) || value[0] is '-' or '+' or '.')
        {
            if (int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number))
                return JsonValue.Create(number)!;
            if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) && double.IsFinite(real))
                return JsonValue.Create(real)!;
            throw Invalid();
        }
        if (!char.IsAsciiLetterOrDigit(value[0]) || value.IndexOf("..") >= 0 ||
            value.IndexOfAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ_0123456789.-/") >= 0) throw Invalid();
        return JsonValue.Create(value.ToString())!;
    }

    internal static InvalidDataException Invalid() =>
        new("Expected an unambiguous scalar model configuration without executable YAML features.");
}
