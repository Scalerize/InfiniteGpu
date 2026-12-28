using InfiniteGPU.Language.Transformer;
using Tokenizers.HuggingFace.Tokenizer;
using Encoding = Tokenizers.HuggingFace.Tokenizer.Encoding;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>Use the checkpoint's vocabulary, normalizer and processor, but let the C# runner own all windows.</summary>
internal sealed class CheckpointTokenizer : IDisposable
{
    private readonly Tokenizer _tokenizer;

    public CheckpointTokenizer(string model, string directory, int index = 1, int count = 1) =>
        _tokenizer = TokenizerSource.Open(model, directory, index, count);

    internal CheckpointTokenizer(string model, string directory, string? maskToken) =>
        _tokenizer = TokenizerSource.Open(model, directory, 1, 1, maskToken);

    public Encoding Encode(string text, bool special = false, string? pair = null, bool offsets = false) =>
        _tokenizer.Encode(text, special, pair, includeTypeIds: true, includeTokens: offsets,
            includeOffsets: offsets, charOffsets: true).Single();

    public long[] Ids(string text, bool special = false) => Encode(text, special).Ids.Select(i => (long)i).ToArray();

    internal int[] TextIds(string text, int? bos = null) => DecoderTokenizer.EncodeText(_tokenizer, text, bos);

    public string Decode(IEnumerable<long> ids, bool skipSpecial = true) =>
        _tokenizer.Decode(ids.Select(i => checked((uint)i)), skipSpecial);

    public void Dispose() => _tokenizer.Dispose();
}
