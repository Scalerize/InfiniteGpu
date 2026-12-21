using Tokenizers.HuggingFace.Tokenizer;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Use the exact tokenizer.json shipped by the model author, without executing model code.</summary>
public sealed class DecoderTokenizer : IDisposable
{
    private readonly Tokenizer _tokenizer;
    public DecoderTokenizer(string directory)
    {
        var path = Path.Combine(directory, "tokenizer.json");
        if (new FileInfo(path).Length is 0 or > 134217728)
            throw new InvalidDataException("Invalid tokenizer size.");
        _tokenizer = Tokenizer.FromFile(path);
    }

    public int[] Encode(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        var encoding = _tokenizer.Encode(text, addSpecialTokens: true).Single();
        return encoding.Ids.Select(i => checked((int)i)).ToArray();
    }

    public string Decode(IEnumerable<int> tokens) => _tokenizer.Decode(tokens.Select(i => checked((uint)i)), true);
    public void Dispose() => _tokenizer.Dispose();
}
