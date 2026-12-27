using System.Text.Json;
using InfiniteGPU.Compute.Models;
using Tokenizers.HuggingFace.Tokenizer;

namespace InfiniteGPU.Language.Transformer;

/// <summary>The runner owns windowing. Keep the vocabulary, normalization, processor and token
/// IDs, while excluding static padding or truncation saved by the checkpoint's training job.</summary>
internal static class TokenizerSource
{
    internal static Tokenizer Open(string model, string scratch, int index = 1, int count = 1) =>
        Open(model, scratch, index, count, null);

    internal static Tokenizer Open(string model, string scratch, int index, int count, string? maskToken)
    {
        string file = LocalVocabulary.JsonName(index, count);
        string? path = index == 1 ? LocalVocabulary.JsonPath(model) : Path.Combine(model, file);
        using var source = path != null ? File.OpenRead(path) : null;
        Span<byte> header = stackalloc byte[4096];
        int length = 0;
        if (source != null)
        {
            if (source.Length == 0) throw new InvalidDataException("Invalid tokenizer size.");
            length = source.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            var outcome = ResetWindow(header[..length], source.Position == source.Length);
            if (outcome == Window.None) return Tokenizer.FromFile(path!);
            if (outcome == Window.Incomplete) length = 0;
        }

        string copy = Path.Combine(scratch, $"tokenizer-{Guid.NewGuid():N}.json");
        try
        {
            using (var stream = new FileStream(copy, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                if (source != null)
                {
                    if (length != 0)
                    {
                        stream.Write(header[..length]);
                        source.CopyTo(stream);
                    }
                    else
                    {
                        // Non-standard property order. Avoid rebuilding the vocabulary through a JSON DOM.
                        source.Position = 0;
                        var bytes = GC.AllocateUninitializedArray<byte>(checked((int)source.Length));
                        source.ReadExactly(bytes);
                        ResetWindow(bytes, true);
                        stream.Write(bytes);
                    }
                }
                else stream.Write(LocalVocabulary.Build(model, null, int.MaxValue, CancellationToken.None, maskToken));
            }
            return Tokenizer.FromFile(copy);
        }
        finally { File.Delete(copy); }
    }

    private enum Window { None, Reset, Incomplete }

    // Standard tokenizer files put both settings before the vocabulary. Replace the exact
    // value spans in a private buffer, keeping the copy the same length as the original.
    private static Window ResetWindow(Span<byte> json, bool final)
    {
        var reader = new Utf8JsonReader(json, isFinalBlock: final, state: default);
        int fields = 0;
        Window result = Window.None;
        while (reader.Read())
        {
            if (reader.CurrentDepth != 1 || reader.TokenType != JsonTokenType.PropertyName) continue;
            int type = reader.ValueTextEquals("truncation") ? 1 : reader.ValueTextEquals("padding") ? 2 : 0;
            if (type == 0) continue;
            if ((fields & type) != 0) throw new InvalidDataException("Duplicate tokenizer option.");
            fields |= type;
            if (!reader.Read()) return Window.Incomplete;
            if (reader.TokenType != JsonTokenType.Null)
            {
                int start = checked((int)reader.TokenStartIndex);
                if (reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("Invalid tokenizer option.");
                if (!reader.TrySkip()) return Window.Incomplete;
                var value = json[start..checked((int)reader.BytesConsumed)];
                if (value.Length < 4) throw new InvalidDataException("Empty tokenizer option.");
                "null"u8.CopyTo(value);
                value[4..].Fill((byte)' ');
                result = Window.Reset;
            }
            if (fields == 3) return result;
        }
        return final ? result : Window.Incomplete;
    }
}
