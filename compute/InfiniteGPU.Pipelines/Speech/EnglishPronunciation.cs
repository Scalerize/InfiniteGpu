using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>English IPA for phonemizing VITS checkpoints. The dictionary is loaded once per worker.</summary>
internal static partial class EnglishPronunciation
{
    private static readonly string[] Small =
        "zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen".Split();
    private static readonly string[] Tens = "zero ten twenty thirty forty fifty sixty seventy eighty ninety".Split();
    private static readonly string[] Letters =
        "eɪ biː siː diː iː ɛf dʒiː eɪtʃ aɪ dʒeɪ keɪ ɛl ɛm ɛn oʊ piː kjuː ɑːɹ ɛs tiː juː viː dʌbəljuː ɛks waɪ ziː".Split();
    private static readonly Dictionary<string, string> Phones = new(StringComparer.Ordinal)
    {
        ["AA"] = "ɑː", ["AE"] = "æ", ["AH"] = "ʌ", ["AO"] = "ɔː", ["AW"] = "aʊ", ["AY"] = "aɪ", ["B"] = "b",
        ["CH"] = "tʃ", ["D"] = "d", ["DH"] = "ð", ["EH"] = "ɛ", ["ER"] = "ɜːɹ", ["EY"] = "eɪ", ["F"] = "f",
        ["G"] = "ɡ", ["HH"] = "h", ["IH"] = "ɪ", ["IY"] = "iː", ["JH"] = "dʒ", ["K"] = "k", ["L"] = "l",
        ["M"] = "m", ["N"] = "n", ["NG"] = "ŋ", ["OW"] = "oʊ", ["OY"] = "ɔɪ", ["P"] = "p", ["R"] = "ɹ",
        ["S"] = "s", ["SH"] = "ʃ", ["T"] = "t", ["TH"] = "θ", ["UH"] = "ʊ", ["UW"] = "uː", ["V"] = "v",
        ["W"] = "w", ["Y"] = "j", ["Z"] = "z", ["ZH"] = "ʒ"
    };
    private static readonly Dictionary<string, string> Weak = new(StringComparer.Ordinal)
    {
        ["a"] = "ə", ["an"] = "ən", ["the"] = "ðə", ["of"] = "əv", ["to"] = "tə", ["and"] = "ænd",
        ["for"] = "fɔːɹ", ["i"] = "aɪ", ["is"] = "ɪz", ["in"] = "ɪn", ["on"] = "ɑːn", ["at"] = "æt", ["it"] = "ɪt"
    };
    private static readonly Lazy<PronunciationLexicon> Dictionary = new(() => new(Weak, Phones));

    [GeneratedRegex(@"[A-Za-z]+(?:'[A-Za-z]+)*|[0-9]+(?:\.[0-9]+)?|[,.;:!?]", RegexOptions.NonBacktracking)]
    private static partial Regex Words();
    [GeneratedRegex(@"(?<=[a-z])(?=[A-Z])")]
    private static partial Regex CamelCase();
    [GeneratedRegex(@"(?<=\d),(?=\d\d\d\b)")]
    private static partial Regex Thousands();

    public static string Convert(string text)
    {
        var normalized = new StringBuilder(text.Length);
        foreach (char ch in text.Replace('’', '\'').Normalize(NormalizationForm.FormKD))
            if (char.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) normalized.Append(ch);
        var input = CamelCase().Replace(Thousands().Replace(normalized.ToString(), ""), " ")
            .Replace("&", " and ").Replace("%", " percent ").Replace("+", " plus ").Replace("=", " equals ").Replace("@", " at ");
        var result = new StringBuilder();
        void Append(string phonemes)
        {
            if (result.Length > 0) result.Append(' ');
            result.Append(phonemes);
        }
        foreach (Match match in Words().Matches(input))
        {
            var word = match.Value;
            if (char.IsAsciiDigit(word[0]))
            {
                var parts = word.Split('.');
                if (parts[0].Length > 12 || word[0] == '0')
                    foreach (char digit in parts[0]) Append(Dictionary.Value[Small[digit - '0']]);
                else foreach (string part in Number(long.Parse(parts[0], CultureInfo.InvariantCulture))) Append(Dictionary.Value[part]);
                if (parts.Length == 2)
                {
                    Append(Dictionary.Value["point"]);
                    foreach (char digit in parts[1]) Append(Dictionary.Value[Small[digit - '0']]);
                }
            }
            else if (!char.IsAsciiLetter(word[0]))
            {
                if (result.Length > 0) result.Append(word);
            }
            else
            {
                var key = word.ToLowerInvariant();
                if (Dictionary.Value.TryGetValue(key, out string? sound) &&
                    !(word.Length is >= 2 and <= 4 && word.All(char.IsAsciiLetterUpper) && !Weak.ContainsKey(key)))
                    Append(sound);
                else foreach (char c in key) if (char.IsAsciiLetterLower(c)) Append(Letters[c - 'a']);
            }
        }
        return result.ToString();
    }

    private static IEnumerable<string> Number(long n)
    {
        foreach (var (scale, unit) in new (int, string)[] { (1_000_000_000, "billion"), (1_000_000, "million"), (1000, "thousand"), (100, "hundred") })
        {
            if (n < scale) continue;
            foreach (var word in Number(n / scale)) yield return word;
            yield return unit;
            n %= scale;
        }
        if (n >= 20)
        {
            yield return Tens[n / 10];
            n %= 10;
        }
        if (n > 0) yield return Small[n];
    }
}
