using System.Buffers.Binary;
using System.Text;
using static InfiniteGPU.Compute.Models.SentencePieceModel;

namespace InfiniteGPU.Compute.Models;

/// <summary>Read the data-only subset of sentencepiece_model.proto: the piece table, trainer
/// settings and normalizer. Every length is bounded by the current message, including unknown fields.</summary>
internal static class SentencePieceReader
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static SentencePieceModel Read(ReadOnlySpan<byte> content, CancellationToken ct)
    {
        if (content.IsEmpty) throw Invalid();
        var data = new Wire(content);
        int pieces = 0;
        ReadOnlySpan<byte> trainer = default, normalizer = default;
        while (data.Next(out int field))
        {
            if ((pieces & 4095) == 0) ct.ThrowIfCancellationRequested();
            switch (field)
            {
                case 1:
                    if (data.Bytes().IsEmpty) throw Invalid();
                    pieces++;
                    break;
                case 2: trainer = data.Bytes(); break;
                case 3: normalizer = data.Bytes(); break;
                case 5:
                    if (!data.Bytes().IsEmpty)
                        throw new NotSupportedException("The SentencePiece model requires a custom denormalizer.");
                    break;
                default: data.Skip(); break;
            }
        }
        if (pieces == 0) throw Invalid();
        var rules = Normalizer(normalizer);
        var settings = Trainer(trainer);
        if (settings.Vocabulary != null && settings.Vocabulary != pieces) throw Invalid();
        string[] tokens = new string[pieces];
        float[] scores = new float[pieces];
        int[] types = new int[pieces];
        data = new(content);
        int next = 0;
        while (data.Next(out int field))
        {
            if (field != 1)
            {
                data.Skip();
                continue;
            }
            if ((next & 4095) == 0) ct.ThrowIfCancellationRequested();
            var piece = new Wire(data.Bytes());
            types[next] = (int)PieceKind.Normal;
            while (piece.Next(out int id))
            {
                switch (id)
                {
                    case 1: tokens[next] = Utf8.GetString(piece.Bytes()); break;
                    case 2: scores[next] = piece.Single(); break;
                    case 3: types[next] = piece.Integer(); break;
                    default: piece.Skip(); break;
                }
            }
            if (string.IsNullOrEmpty(tokens[next])) throw Invalid();
            next++;
        }
        return new(tokens, scores, types, settings.Unigram, settings.Unknown, settings.Bos, settings.Eos,
            rules, ByteFallback: settings.ByteFallback);
    }

    private readonly record struct Training(bool Unigram, int Unknown, int? Bos, int? Eos, int? Vocabulary, bool ByteFallback);

    private static Training Trainer(ReadOnlySpan<byte> content)
    {
        var reader = new Wire(content);
        int model = 1, unknown = 0, bos = 1, eos = 2;
        int? size = null;
        bool bytes = false;
        while (reader.Next(out int field))
        {
            switch (field)
            {
                case 3: model = reader.Integer(); break;
                case 4: size = reader.Integer(); break;
                case 24:
                    if (reader.Boolean()) throw new NotSupportedException("SentencePiece suffix whitespace is not supported.");
                    break;
                case 35: bytes = reader.Boolean(); break;
                case 40: unknown = reader.Integer(); break;
                case 41: bos = reader.Integer(); break;
                case 42: eos = reader.Integer(); break;
                default: reader.Skip(); break;
            }
        }
        if (model is not (1 or 2)) throw new NotSupportedException("Expected a SentencePiece Unigram or BPE model.");
        return new(model == 1, unknown, bos < 0 ? null : bos, eos < 0 ? null : eos, size, bytes);
    }

    private static SentencePieceRules Normalizer(ReadOnlySpan<byte> content)
    {
        var reader = new Wire(content);
        bool prefix = true, collapse = true, escape = true;
        byte[]? table = null;
        while (reader.Next(out int field))
        {
            switch (field)
            {
                case 2:
                    table = reader.Bytes().ToArray();
                    break;
                case 3: prefix = reader.Boolean(); break;
                case 4: collapse = reader.Boolean(); break;
                case 5: escape = reader.Boolean(); break;
                default: reader.Skip(); break;
            }
        }
        return new(prefix, collapse, escape, table);
    }

    private ref struct Wire(ReadOnlySpan<byte> message)
    {
        private ReadOnlySpan<byte> _rest = message;
        private int _type;

        public bool Next(out int field)
        {
            field = 0;
            if (_rest.IsEmpty) return false;
            ulong key = Varint();
            if (key < 8 || key > uint.MaxValue) throw Invalid();
            field = (int)(key >> 3);
            _type = (int)(key & 7);
            return true;
        }

        public int Integer()
        {
            if (_type != 0) throw Invalid();
            ulong value = Varint();
            if (value is > int.MaxValue and < 0xffffffff80000000UL) throw Invalid();
            return unchecked((int)value);
        }

        public bool Boolean() => Integer() switch { 0 => false, 1 => true, _ => throw Invalid() };

        public float Single() => _type == 5 ? BinaryPrimitives.ReadSingleLittleEndian(Take(4)) : throw Invalid();

        public ReadOnlySpan<byte> Bytes()
        {
            if (_type != 2) throw Invalid();
            ulong length = Varint();
            if (length > (ulong)_rest.Length) throw Invalid();
            return Take((int)length);
        }

        public void Skip()
        {
            switch (_type)
            {
                case 0: Varint(); break;
                case 1: Take(8); break;
                case 2: Bytes(); break;
                case 5: Take(4); break;
                default: throw Invalid();
            }
        }

        private ReadOnlySpan<byte> Take(int length)
        {
            if ((uint)length > (uint)_rest.Length) throw Invalid();
            var value = _rest[..length];
            _rest = _rest[length..];
            return value;
        }

        private ulong Varint()
        {
            ulong result = 0;
            for (int shift = 0; shift <= 63; shift += 7)
            {
                if (_rest.IsEmpty) throw Invalid();
                byte part = _rest[0];
                _rest = _rest[1..];
                if (shift == 63 && part > 1) throw Invalid();
                result |= (ulong)(part & 127) << shift;
                if (part < 128) return result;
            }
            throw Invalid();
        }
    }
}
