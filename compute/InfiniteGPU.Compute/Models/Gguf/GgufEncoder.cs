using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Translate a GGUF encoder directory into the existing bidirectional attention
/// program. The shape checker sees logical dimensions. The range reader sees original bytes.</summary>
internal sealed record GgufEncoder(CheckpointBinding Binding, WeightSlice[] Weights, byte[] Config)
{
    internal static GgufEncoder Bind(GgufHeader header, IReadOnlyList<GgufTensor> directory)
    {
        if (header.Architecture != "bert" || header.Text("tokenizer.ggml.model") != "bert" ||
            header.Flag("bert.attention.causal")) throw new NotSupportedException(TensorProgram.Unknown);
        int width = header.Number("bert.embedding_length");
        int feed = header.Number("bert.feed_forward_length");
        int heads = header.Number("bert.attention.head_count");
        int layers = header.Number("bert.block_count");
        int context = header.Number("bert.context_length");
        int types = header.Number("tokenizer.ggml.token_type_count", 1);
        double epsilon = header.Real("bert.attention.layer_norm_epsilon", 1e-12);
        if (width <= 0 || feed <= 0 || heads <= 0 || width % heads != 0 || layers < 1 || layers > directory.Count ||
            epsilon <= 0 || context < 3 || types < 1 || header.Vocabulary < 1 ||
            header.Number("bert.attention.head_count_kv", heads) != heads)
            throw GgufHeader.Invalid();

        var source = directory.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var physical = new List<WeightSlice>(directory.Count);
        Map("token_embd.weight", "embeddings.word_embeddings.weight", header.Vocabulary, width);
        Map("position_embd.weight", "embeddings.position_embeddings.weight", context, width);
        bool hasTypes = source.ContainsKey("token_types.weight");
        if (hasTypes) Map("token_types.weight", "embeddings.token_type_embeddings.weight", types, width);
        Norm("token_embd_norm", "embeddings.LayerNorm");
        for (int i = 0; i < layers; i++)
        {
            string key = $"blk.{i}.", path = $"encoder.layer.{i}.";
            Linear(key + "attn_q", path + "attention.self.query", width, width);
            Linear(key + "attn_k", path + "attention.self.key", width, width);
            Linear(key + "attn_v", path + "attention.self.value", width, width);
            Linear(key + "attn_output", path + "attention.output.dense", width, width);
            Norm(key + "attn_output_norm", path + "attention.output.LayerNorm");
            Linear(key + "ffn_up", path + "intermediate.dense", feed, width);
            Linear(key + "ffn_down", path + "output.dense", width, feed);
            Norm(key + "layer_output_norm", path + "output.LayerNorm");
        }

        bool rank = source.ContainsKey("cls.output.weight");
        if (source.ContainsKey("cls.weight")) Linear("cls", "pooler.dense", width, width);
        if (rank) Linear("cls.output", "classifier", 1, width);
        if (source.Count != 0) throw new NotSupportedException(TensorProgram.Unknown);
        string pooling = header.Number("bert.pooling_type", rank ? 4 : 1) switch
        {
            0 or 1 => "mean",
            2 => "cls",
            3 => "last",
            4 when rank => "cls",
            _ => throw new NotSupportedException(TensorProgram.Unknown)
        };
        var description = JsonSerializer.SerializeToElement(new
        {
            model_type = "bert", hidden_size = width, intermediate_size = feed, num_attention_heads = heads,
            num_hidden_layers = layers, max_position_embeddings = context, type_vocab_size = hasTypes ? types : 1,
            layer_norm_eps = epsilon, vocab_size = header.Vocabulary, pad_token_id = header.Number("tokenizer.ggml.padding_token_id", 0),
            sentence_pooling = pooling, pair_score = rank
        });
        var binding = TensorSchema.Bind(description, physical);
        return new(binding, physical.OrderBy(s => s.File, StringComparer.Ordinal).ThenBy(s => s.Offset).ToArray(),
            binding.ResolvedConfig ?? JsonSerializer.SerializeToUtf8Bytes(description));

        void Norm(string key, string name)
        {
            Map(key + ".weight", name + ".weight", width);
            Map(key + ".bias", name + ".bias", width);
        }
        void Linear(string key, string name, int rows, int columns)
        {
            Map(key + ".weight", name + ".weight", rows, columns);
            if (source.ContainsKey(key + ".bias")) Map(key + ".bias", name + ".bias", rows);
        }
        void Map(string key, string name, params long[] expected)
        {
            if (!source.Remove(key, out var item) || item.Volume == null ||
                !item.Dimensions.AsSpan().SequenceEqual(expected) &&
                !(key == "cls.output.weight" && item.Dimensions is [var vector] && vector == width))
                throw new InvalidDataException(TensorProgram.Incomplete);
            string dtype = item.Type switch
            {
                GgmlType.F32 => "F32", GgmlType.F16 => "F16", GgmlType.Bf16 => "BF16",
                _ when expected.Length == 2 && GgmlBlock.IsQuantized(item.Type) => "U8",
                _ => throw new NotSupportedException(TensorProgram.Incomplete)
            };
            var slice = new WeightSlice(name, item.Volume, item.Offset, item.Length, dtype, expected);
            if (dtype == "U8")
            {
                long stride = GgmlBlock.For(item.Type).RowBytes(expected[1]);
                slice = slice with { Dimensions = [expected[0], stride], Ggml = item.Type };
            }
            physical.Add(slice);
        }
    }
}
