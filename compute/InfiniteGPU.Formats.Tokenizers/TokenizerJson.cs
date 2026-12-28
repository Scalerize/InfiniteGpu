using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

internal readonly record struct TokenizerSymbol(int Index, string Content, bool Special,
    bool Normalized = false, bool SingleWord = false, bool LeftStrip = false, bool RightStrip = false);

/// <summary>Serialize only the inert operators accepted by the existing offline tokenizer.</summary>
internal sealed class TokenizerJson : IDisposable
{
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private readonly int _limit;
    private readonly CancellationToken _cancellation;
    internal Utf8JsonWriter Writer { get; }

    internal TokenizerJson(int limit, CancellationToken cancellation)
    {
        _limit = limit;
        _cancellation = cancellation;
        Writer = new(_buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Writer.WriteStartObject();
        Writer.WriteString("version", "1.0");
        Writer.WriteNull("truncation");
        Writer.WriteNull("padding");
        CheckSize();
    }

    internal void CheckSize(long additional = 0)
    {
        _cancellation.ThrowIfCancellationRequested();
        if (additional < 0 || additional > _limit - Writer.BytesCommitted - Writer.BytesPending)
            throw new InvalidDataException("Tokenizer exceeds the configured metadata budget.");
    }

    internal void Added(TokenizerSymbol symbol)
    {
        CheckSize(symbol.Content.Length);
        Writer.WriteStartObject();
        Writer.WriteNumber("id", symbol.Index);
        Writer.WriteString("content", symbol.Content);
        Writer.WriteBoolean("single_word", symbol.SingleWord);
        Writer.WriteBoolean("lstrip", symbol.LeftStrip);
        Writer.WriteBoolean("rstrip", symbol.RightStrip);
        Writer.WriteBoolean("normalized", symbol.Normalized);
        Writer.WriteBoolean("special", symbol.Special);
        Writer.WriteEndObject();
    }

    internal void PostProcessor(string[] tokens, int? bos, int? eos, bool wrapPair,
        Dictionary<int, TokenizerSymbol>? added = null, int secondSegment = 1)
    {
        if (bos == null && eos == null) return;
        Writer.WriteStartObject("post_processor");
        Writer.WriteString("type", "TemplateProcessing");
        Writer.WriteStartArray("single");
        Sequence("A", 0, true);
        Writer.WriteEndArray();
        Writer.WriteStartArray("pair");
        Sequence("A", 0, true);
        Sequence("B", secondSegment, wrapPair);
        Writer.WriteEndArray();
        Writer.WriteStartObject("special_tokens");
        if (bos.HasValue) Describe(bos.Value);
        if (eos.HasValue && eos != bos) Describe(eos.Value);
        Writer.WriteEndObject();
        Writer.WriteEndObject();

        void Sequence(string name, int segment, bool wrap)
        {
            if (wrap && bos.HasValue) Special(bos.Value, segment);
            JsonSerializer.Serialize(Writer, new { Sequence = new { id = name, type_id = segment } });
            if (wrap && eos.HasValue) Special(eos.Value, segment);
        }

        string Name(int index) => (uint)index < (uint)tokens.Length ? tokens[index] :
            added != null && added.TryGetValue(index, out var item) ? item.Content :
            throw new InvalidDataException("Invalid tokenizer boundary ID.");

        void Special(int index, int segment) =>
            JsonSerializer.Serialize(Writer, new { SpecialToken = new { id = Name(index), type_id = segment } });

        void Describe(int index)
        {
            string symbol = Name(index);
            Writer.WritePropertyName(symbol);
            JsonSerializer.Serialize(Writer, new { id = symbol, ids = new[] { index }, tokens = new[] { symbol } });
        }
    }

    internal byte[] Finish()
    {
        Writer.WriteEndObject();
        Writer.Flush();
        CheckSize();
        return _buffer.WrittenSpan.ToArray();
    }

    public void Dispose() => Writer.Dispose();
}
