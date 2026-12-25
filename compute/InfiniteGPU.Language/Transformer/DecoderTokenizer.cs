using Tokenizers.HuggingFace.Tokenizer;

namespace InfiniteGPU.Language.Transformer;

public interface IDecoderTokenizer
{
    int[] Encode(string text);
    string Decode(IEnumerable<int> tokens);
}

/// <summary>Tokenize the full request. The decoder enforces the negotiated context after tokenization.</summary>
public sealed class DecoderTokenizer : IDecoderTokenizer, IDisposable
{
    private readonly Tokenizer _tokenizer;
    public DecoderTokenizer(string directory, string? scratchDirectory = null) =>
        _tokenizer = TokenizerSource.Open(directory, scratchDirectory ?? Path.GetTempPath());

    public int[] Encode(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        var encoding = _tokenizer.Encode(text, addSpecialTokens: true).Single();
        return encoding.Ids.Select(i => checked((int)i)).ToArray();
    }

    public string Decode(IEnumerable<int> tokens) => _tokenizer.Decode(tokens.Select(i => checked((uint)i)), true);
    public void Dispose() => _tokenizer.Dispose();
}
