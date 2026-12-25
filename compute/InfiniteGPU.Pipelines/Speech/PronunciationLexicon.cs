using System.IO.Compression;
using System.Text;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Index the original text once and decode only words from the current input.</summary>
internal sealed class PronunciationLexicon
{
    private readonly Dictionary<string, string> _weak;
    private readonly Dictionary<string, string> _phones;
    private readonly Dictionary<ReadOnlyMemory<char>, ReadOnlyMemory<char>> _entries;

    private sealed class Spelling : IEqualityComparer<ReadOnlyMemory<char>>
    {
        public bool Equals(ReadOnlyMemory<char> x, ReadOnlyMemory<char> y) => x.Span.SequenceEqual(y.Span);
        public int GetHashCode(ReadOnlyMemory<char> text) => string.GetHashCode(text.Span, StringComparison.Ordinal);
    }

    internal PronunciationLexicon(Dictionary<string, string> weak, Dictionary<string, string> phones)
    {
        _weak = weak;
        _phones = phones;
        using var resource = typeof(PronunciationLexicon).Assembly.GetManifestResourceStream(
            "InfiniteGPU.Pipelines.Speech.Data.cmudict.dict.gz") ?? throw new InvalidDataException("Missing pronunciation dictionary.");
        using var reader = new StreamReader(new GZipStream(resource, CompressionMode.Decompress));
        var text = reader.ReadToEnd().AsMemory();
        _entries = new(text.Span.Count('\n') + 1, new Spelling());
        foreach (var range in text.Span.Split('\n'))
        {
            var line = text[range];
            int end = line.Span.IndexOf(' ');
            if (end < 1 || line.Span[end - 1] == ')') continue;
            _entries.TryAdd(line[..end], line[(end + 1)..]);
        }
    }

    internal string this[string key] => TryGetValue(key, out string sound)
        ? sound : throw new InvalidDataException("Incomplete pronunciation dictionary.");

    internal bool TryGetValue(string key, out string sound)
    {
        if (_weak.TryGetValue(key, out sound!)) return true;
        if (!_entries.TryGetValue(key.AsMemory(), out var entry))
        {
            sound = "";
            return false;
        }
        var codes = entry.Span.TrimEnd();
        var phones = _phones.GetAlternateLookup<ReadOnlySpan<char>>();
        var sounds = new StringBuilder(key.Length + 4);
        foreach (var range in codes.Split(' '))
        {
            var code = codes[range];
            if (code.IsEmpty) continue;
            if (code[0] == '#') break;
            if (code is "AH0" or "ER0" or "IY0" or "UW0")
                sounds.Append(code switch { "AH0" => "ə", "ER0" => "ɚ", "IY0" => "i", _ => "u" });
            else
            {
                if (code[^1] is '1' or '2') sounds.Append(code[^1] == '1' ? 'ˈ' : 'ˌ');
                sounds.Append(phones[char.IsAsciiDigit(code[^1]) ? code[..^1] : code]);
            }
        }
        sound = sounds.ToString();
        return true;
    }
}
