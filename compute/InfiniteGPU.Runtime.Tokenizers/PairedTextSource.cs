using InfiniteGPU.Compute.Models;
using Tokenizers.HuggingFace.Tokenizer;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>Source-only segmentation for a model whose input and output piece IDs
/// are assigned by external vocabularies. The decoder uses the ordinary target tokenizer.</summary>
internal sealed class PairedTextSource : IDisposable
{
    private readonly Tokenizer _tokenizer;
    private readonly PairedSentencePiece.Input _source;

    internal PairedTextSource(PairedSentencePiece.Input source, string directory)
    {
        // The native tokenizer owns the parsed model. Keep only the external
        // ID map and language tags for the remaining lifetime of this stage.
        _source = source with { Json = [] };
        var path = Path.Combine(directory, $"source-{Guid.NewGuid():N}.json");
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                stream.Write(source.Json);
            _tokenizer = Tokenizer.FromFile(path);
        }
        finally { File.Delete(path); }
    }

    internal long[] Ids(string text, int eos)
    {
        int? language = null;
        if (_source.Languages.Count > 0 && text.StartsWith(">>", StringComparison.Ordinal))
        {
            int end = text.IndexOf("<<", 2, StringComparison.Ordinal);
            if (end > 2 && _source.Languages.TryGetValue(text[..(end + 2)], out int token))
            {
                language = token;
                text = text[(end + 2)..];
            }
        }
        return _source.Map(_tokenizer.Encode(text, false).Single().Ids.ToArray(), eos, language);
    }

    public void Dispose() => _tokenizer.Dispose();
}
