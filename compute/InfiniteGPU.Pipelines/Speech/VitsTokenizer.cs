using System.Text;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed class VitsTokenizer(string model)
{
    private readonly Dictionary<string, int> _vocab = Configuration.Read<Dictionary<string, int>>(model, "vocab.json");
    private readonly VitsTokens _options = Configuration.ReadOrDefault<VitsTokens>(model, "tokenizer_config.json");

    public IEnumerable<long[]> Windows(string input, int characters)
    {
        bool any = false;
        foreach (string part in SpeechText.Split(input, characters))
        {
            string text = _options.Phonemize ? EnglishPronunciation.Convert(part) :
                _options.Normalize ? part.ToLowerInvariant() : part;
            if (_options.Language == "ron") text = text.Replace('ț', 'ţ');
            if (_options.IsUroman && text.Any(c => c > 127))
                throw new NotSupportedException("This tokenizer requires a romanized input.");

            foreach (string window in SpeechText.Split(text, characters))
            {
                var ids = new List<long>();
                if (_options.AddBlank) ids.Add(0);
                foreach (var rune in window.EnumerateRunes())
                {
                    if (!_vocab.TryGetValue(rune.ToString(), out int id)) continue;
                    ids.Add(id);
                    if (_options.AddBlank) ids.Add(0);
                }
                if (ids.Count <= (_options.AddBlank ? 1 : 0)) continue;
                any = true;
                yield return ids.ToArray();
            }
        }
        if (!any) throw new InvalidDataException("The selected vocabulary cannot represent this input.");
    }
}
