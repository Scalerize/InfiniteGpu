using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    private static IEnumerable<TensorShape> Gated(TransformerShape shape, GatedStorage storage, LayerRange layers)
    {
        const string prefix = GatedDecoderGeometry.Language;
        int width = shape.Width, query = shape.QueryWidth, kv = shape.KeyValueWidth, expansion = shape.Expansion;
        if (layers.Start == 0)
            foreach (var t in Projection(prefix + "embed_tokens", shape.Vocabulary, width, storage.Tokens))
                yield return t;
        for (int i = layers.Start; i < layers.End; i++)
        {
            string root = prefix + $"layers.{i}.";
            var layer = storage.Layers[i];
            yield return Norm(root + "input_layernorm");
            yield return Norm(root + "post_attention_layernorm");
            yield return Norm(root + "pre_feedforward_layernorm");
            yield return Norm(root + "post_feedforward_layernorm");
            foreach (var t in Projection(root + "self_attn.q_proj", query, width, layer.Query)) yield return t;
            foreach (var t in Projection(root + "self_attn.k_proj", kv, width, layer.Key)) yield return t;
            foreach (var t in Projection(root + "self_attn.v_proj", kv, width, layer.Value)) yield return t;
            foreach (var t in Projection(root + "self_attn.gate_proj", query, width, layer.AttentionGate)) yield return t;
            foreach (var t in Projection(root + "self_attn.o_proj", width, query, layer.Output)) yield return t;
            foreach (var t in Projection(root + "mlp.gate_proj", expansion, width, layer.Gate)) yield return t;
            foreach (var t in Projection(root + "mlp.up_proj", expansion, width, layer.Up)) yield return t;
            foreach (var t in Projection(root + "mlp.down_proj", width, expansion, layer.Down)) yield return t;
        }
        if (layers.End != shape.Layers) yield break;
        yield return Norm(prefix + "norm");
        foreach (var t in Projection("lm_head", shape.Vocabulary, width, storage.Head)) yield return t;

        TensorShape Norm(string name) => new(name + ".weight", [width]) { StorageType = storage.NormType };
    }

    private static IEnumerable<TensorShape> Projection(string name, int rows, int columns, ProjectionStorage encoding)
    {
        string key = name + ".weight";
        if (encoding < ProjectionStorage.MxFp8)
        {
            string type = encoding == ProjectionStorage.Float ? "F32" : encoding == ProjectionStorage.Half ? "F16" : "BF16";
            yield return new(key, [rows, columns]) { StorageType = type };
            yield break;
        }
        if (encoding == ProjectionStorage.MxFp8)
        {
            if (columns % 32 != 0) throw new InvalidDataException("Invalid MXFP8 row size.");
            yield return new(key, [rows, columns]) { StorageType = "F8_E4M3" };
            yield return new(key + "_scale_inv", [rows, columns / 32]) { StorageType = "U8" };
            yield break;
        }
        if (columns % 16 != 0) throw new InvalidDataException("Invalid NVFP4 row size.");
        long[] scalar = encoding is ProjectionStorage.NvFp4Vector or ProjectionStorage.NvFp4WithVectorInput or
            ProjectionStorage.NvFp4VectorWithScalarInput ? [1] : [];
        yield return new(key, [rows, columns / 2]) { StorageType = "U8" };
        yield return new(key + "_scale", [rows, columns / 16]) { StorageType = "F8_E4M3" };
        yield return new(key + "_scale_2", scalar) { StorageType = "F32" };
        if (encoding >= ProjectionStorage.NvFp4WithInput)
        {
            long[] input = encoding is ProjectionStorage.NvFp4WithVectorInput or
                ProjectionStorage.NvFp4ScalarWithVectorInput ? [1] : [];
            yield return new(name + ".input_scale", input) { StorageType = "F32" };
        }
    }
}
