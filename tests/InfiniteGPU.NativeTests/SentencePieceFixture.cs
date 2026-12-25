using System.Text;
using InfiniteGPU.Compute.Models;

/// <summary>Two serializers of the same tiny, deliberately non-ranked BPE vocabulary.</summary>
internal sealed class SentencePieceFixture(bool fallback = true)
{
    internal const int FirstByte = 9;
    internal string[] Tokens { get; } = ["<unk>", "<s>", "</s>", "▁", "a", "b", "c", "ab", "bc",
        .. Enumerable.Range(0, fallback ? 256 : 0).Select(n => $"<0x{n:X2}>")];

    private static int Kind(int i) => i switch { 0 => 2, 1 or 2 => 3, >= FirstByte => 6, _ => 1 };
    private static float Score(int i) => i switch { 7 => -8, 8 => -1, _ => -20 };

    internal byte[] Proto(int algorithm = 2)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        for (int i = 0; i < Tokens.Length; ++i)
        {
            Message(1, piece =>
            {
                piece.Write((byte)10);
                piece.Write(Tokens[i]);
                piece.Write((byte)21);
                piece.Write(Score(i));
                piece.Write((byte)24);
                piece.Write7BitEncodedInt(Kind(i));
            });
        }
        Message(2, trainer =>
        {
            trainer.Write((byte)24);
            trainer.Write7BitEncodedInt(algorithm);
            trainer.Write((byte)32);
            trainer.Write7BitEncodedInt(Tokens.Length);
            trainer.Write7BitEncodedInt(35 << 3);
            trainer.Write(fallback);
        });
        Message(3, normalizer =>
        {
            normalizer.Write((byte)32);
            normalizer.Write(false);
        });
        return output.ToArray();

        void Message(int field, Action<BinaryWriter> payload)
        {
            using var inner = new MemoryStream();
            using (var child = new BinaryWriter(inner, Encoding.UTF8, true)) payload(child);
            writer.Write7BitEncodedInt((field << 3) | 2);
            writer.Write7BitEncodedInt((int)inner.Length);
            writer.Write(inner.GetBuffer(), 0, (int)inner.Length);
        }
    }

    internal byte[] Header(bool missing = false, uint scoreType = 6, bool invalid = false)
    {
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        writer.Write(0x46554747);
        writer.Write(3);
        writer.Write(0L);
        writer.Write(missing ? 5L : 6L);
        Key("split.no", 4);
        writer.Write(0);
        Key("split.count", 4);
        writer.Write(2);
        Key("tokenizer.ggml.model", 8);
        Text("llama");
        ArrayKey("tokenizer.ggml.tokens", 8);
        foreach (var token in Tokens) Text(token);
        ArrayKey("tokenizer.ggml.token_type", 5);
        for (int i = 0; i < Tokens.Length; ++i) writer.Write(Kind(i));
        if (!missing)
        {
            ArrayKey("tokenizer.ggml.scores", scoreType);
            for (int i = 0; i < Tokens.Length; ++i) writer.Write(invalid && i == 7 ? float.NaN : Score(i));
        }
        while (output.Length % 32 != 0) writer.Write((byte)0);
        return output.ToArray();

        void Text(string token)
        {
            byte[] data = Encoding.UTF8.GetBytes(token);
            writer.Write(data.LongLength);
            writer.Write(data);
        }

        void Key(string key, uint type)
        {
            Text(key);
            writer.Write(type);
        }

        void ArrayKey(string key, uint type)
        {
            Key(key, 9);
            writer.Write(type);
            writer.Write(Tokens.LongLength);
        }
    }

    internal static async Task<GgufHeader> ParseAsync(byte[] header, CancellationToken ct) =>
        await GgufHeader.ReadAsync(header.LongLength, header.Length, true, (offset, memory, _) =>
        {
            header.AsSpan(checked((int)offset), memory.Length).CopyTo(memory.Span);
            return Task.CompletedTask;
        }, ct);
}
