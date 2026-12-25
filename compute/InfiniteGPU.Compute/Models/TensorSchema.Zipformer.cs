using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private TensorProgram? Zipformer()
    {
        if (!Has("encoder_embed.convnext.depthwise_conv.weight") || !Has("encoder_embed.out.weight") ||
            !_config.TryGetProperty("runtime_config", out var runtime) || runtime.ValueKind != JsonValueKind.Object)
            return null;
        bool projected = Has("encoder.encoders.0.proj.weight");
        if (!projected && !Has("encoder.downsample_output.bias")) return null;
        int Read(string key, int fallback = -1)
        {
            if (!runtime.TryGetProperty(key, out var item)) return fallback;
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int n) || n < 0)
                throw new NotSupportedException(TensorProgram.Incomplete);
            return n;
        }

        int count = Read("n_stacks");
        if (count < 1 || count > _tensors.Count) throw new NotSupportedException(TensorProgram.Incomplete);
        var stacks = new ZipformerStack[count];
        int first = 1;
        for (int i = 0; i < count; ++i)
        {
            string root = $"encoder.encoders.{i}.";
            bool nested = Has(root + "downsample.bias");
            int layers = Count(root + (nested ? "encoder.layers." : "layers."), ".feed_forward1.in_proj.weight");
            int reduction = Read($"downsampling_factor.{i}");
            int width = Read($"encoder_dim.{i}"), heads = Read($"num_heads.{i}");
            int query = Read($"query_head_dim.{i}"), value = Read($"value_head_dim.{i}"), pos = Read($"pos_head_dim.{i}");
            int kernel = Read($"cnn_module_kernel.{i}");
            if (layers != Read($"num_encoder_layers.{i}") || width < 1 || heads < 1 || reduction < 1 ||
                query < 1 || value < 1 || pos < 1 || kernel < 0 || !projected && (kernel % 2 == 0 || nested != (reduction > 1)))
                throw new NotSupportedException(TensorProgram.Incomplete);
            if (projected)
            {
                Matrix(root + "proj.weight", width, (long)(i == 0 ? width : stacks[0].Width) * reduction);
                Vector(root + "input_scale", 1);
                Vector(root + "residual_scales", layers + 1);
            }
            else if (nested)
            {
                Vector(root + "downsample.bias", reduction);
                Vector(root + "out_combiner.bypass_scale", width);
            }
            int basis = projected ? (int)Shape(root + "layers.0.self_attn.rel_pos.weight", 3)[2] : Read("pos_dim");
            if (basis < (projected ? 4 : 2) || basis % 2 != 0) throw new NotSupportedException(TensorProgram.Incomplete);
            var group = new ZipformerStack(i, first, layers, width, reduction, heads, query, value, pos, kernel, 0, basis, nested);
            int expansion = 0;
            for (int j = 0; j < layers; ++j)
            {
                string layer = group.LayerPrefix + j + ".";
                int hidden = projected ? ZapformerLayer(layer, group) : ZipformerLayer(layer, group);
                expansion = Math.Max(expansion, hidden);
            }
            stacks[i] = group with { Expansion = expansion };
            first = checked(first + layers);
        }

        int output = projected ? Read("output_downsampling_factor") : (int)Shape("encoder.downsample_output.bias", 1)[0];
        int input = stacks[0].Width;
        if (output < 1) throw new NotSupportedException(TensorProgram.Incomplete);
        if (projected)
        {
            int alignment = Math.Max(output, stacks.Max(s => s.Reduction));
            if (alignment % output != 0 || stacks.Any(s => alignment % s.Reduction != 0))
                throw new NotSupportedException(TensorProgram.Incomplete);
            ZipScalar("encoder.out_norm.scale");
            ZipScalar("encoder.out_norm.eps");
        }
        var stem = ZipformerStem(input, projected);
        int n = Read("n_langs", 1);
        if (n < 1 || !_config.TryGetProperty("text_config", out var text) || text.ValueKind != JsonValueKind.Object ||
            n > text.GetPropertyCount())
            throw new NotSupportedException(TensorProgram.Incomplete);
        var languages = new string[n];
        for (int i = 0; i < n; ++i)
        {
            if (!text.TryGetProperty($"lang.{i}", out var code) || code.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(code.GetString())) throw new NotSupportedException(TensorProgram.Incomplete);
            languages[i] = code.GetString()!;
        }
        if (Has("lang_embed.weight")) ZipLanguages("lang_embed.weight", input, n);
        int vocab = 0, decoder = 0, context = 0, shared = 0, perLanguage = 0;
        int blank = Read("blank", 0);
        bool durations = Has("joiner.duration_linear.weight");
        int symbols = Read("max_symbols_per_step", durations ? 5 : 3);
        if (Has("joiner.output_linear.weight"))
        {
            (vocab, decoder, context) = ZipformerHead(projected ? checked(input * output) : stacks.Max(s => s.Width), n);
            if (blank >= vocab || context != Read("context", context) || symbols < 1)
                throw new NotSupportedException(TensorProgram.Incomplete);
            shared = Read("shared", vocab);
            perLanguage = Read("lang_size", 0);
            // Several languages may share the same token IDs, even if training described one block per language.
            if ((long)shared + perLanguage == vocab) (shared, perLanguage) = (vocab, 0);
            long enabled = shared + (long)n * perLanguage;
            if (enabled <= blank || enabled > vocab) throw new NotSupportedException(TensorProgram.Incomplete);
            vocab = (int)enabled;
        }

        var shape = new ZipformerGeometry(stacks, projected, output, stem.First, stem.Middle, stem.Last, stem.Expanded,
            vocab, decoder, context, blank, languages, shared, perLanguage, Read("first_block_all", 1) != 0, symbols);
        Resolved["zipformer"] = JsonSerializer.SerializeToNode(shape, ZipformerGeometry.Options);
        string implementation = projected ? "zapformer" : "zipformer";
        return vocab == 0 ? Model(implementation, "audio-feature-extraction") :
            Model(implementation, "automatic-speech-recognition", "audio-feature-extraction");
    }

    private (int First, int Middle, int Last, int Expanded) ZipformerStem(int output, bool projected)
    {
        const string prefix = "encoder_embed.";
        int Convolution(int index, int channels)
        {
            string key = prefix + $"conv.{index}";
            int rows = (int)Shape(key + ".weight", 4)[0];
            Kernel(key + ".weight", rows, channels, 3, 3);
            Vector(key + ".bias", rows);
            return rows;
        }
        int first = Convolution(0, 1), middle = Convolution(projected ? 3 : 4, first);
        int last = Convolution(projected ? 5 : 7, middle);
        const string conv = prefix + "convnext.";
        int expansion = (int)Shape(conv + "pointwise_conv1.weight", 4)[0];
        Kernel(conv + "depthwise_conv.weight", last, 1, 7, 7);
        Vector(conv + "depthwise_conv.bias", last);
        Kernel(conv + "pointwise_conv1.weight", expansion, last, 1, 1);
        Vector(conv + "pointwise_conv1.bias", expansion);
        Kernel(conv + "pointwise_conv2.weight", last, expansion, 1, 1);
        Vector(conv + "pointwise_conv2.bias", last);
        ZipLinear(prefix + "out", output, (long)last * ZipformerGeometry.Frequencies);
        if (!projected)
        {
            Vector(prefix + "out_norm.bias", output);
            ZipScalar(prefix + "out_norm.log_scale");
        }
        return (first, middle, last, expansion);
    }

    private void ZipLanguages(string name, int width, int count)
    {
        long[] shape = Shape(name, 2);
        if (shape[1] != width || shape[0] < count) throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private void ZipLinear(string name, long rows, long columns)
    {
        Matrix(name + ".weight", rows, columns);
        Vector(name + ".bias", rows);
    }

    private void ZipScalar(string key) => Shape(key, 0);

    private void ZipShape(string key, params long[] expected)
    {
        if (!Shape(key, expected.Length).AsSpan().SequenceEqual(expected))
            throw new NotSupportedException(TensorProgram.Incomplete);
    }

    private int ZipFeedForward(string prefix, int width)
    {
        int hidden = (int)Shape(prefix + ".in_proj.weight", 2)[0];
        ZipLinear(prefix + ".in_proj", hidden, width);
        ZipLinear(prefix + ".out_proj", width, hidden);
        return hidden;
    }
}
