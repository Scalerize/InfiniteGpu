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
    private readonly int? _bos;

    public DecoderTokenizer(string directory, string? scratchDirectory = null, int? bos = null)
    {
        _tokenizer = TokenizerSource.Open(directory, scratchDirectory ?? Path.GetTempPath());
        _bos = bos;
    }

    public int[] Encode(string text) => EncodeText(_tokenizer, text, _bos);

    // Gated checkpoints declare their own BOS. A saved tokenizer may already add it.
    internal static int[] EncodeText(Tokenizer tokenizer, string text, int? bos)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        var encoding = tokenizer.Encode(text, addSpecialTokens: true).Single();
        var ids = encoding.Ids.Select(i => checked((int)i)).ToArray();
        if (bos is { } first && (ids.Length == 0 || ids[0] != first)) return [first, .. ids];
        return ids;
    }

    public string Decode(IEnumerable<int> tokens) => _tokenizer.Decode(tokens.Select(i => checked((uint)i)), true);
    public void Dispose() => _tokenizer.Dispose();
}
