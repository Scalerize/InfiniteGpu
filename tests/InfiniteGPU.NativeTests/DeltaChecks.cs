using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

/// <summary>Convert a small unquantized reference checkpoint for a differential test of the two
/// physical conventions. No model-specific repository name, remote code or external converter.</summary>
internal static partial class DeltaChecks
{
    internal static async Task RunAsync(string directory, CancellationToken ct)
    {
        set_num_threads(1);
        CheckRecurrence(ct);
        var config = DecoderConfig.Read(directory);
        var original = new SafeTensorArchive(directory);
        if (config.Shape.Delta is not { RawParameters: true } delta || delta.KeyHeads == delta.ValueHeads)
            throw new ArgumentException("Expected unconverted grouped delta attention.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Differential-");
        try
        {
            var reference = await Predict(config, original, false, 8);
            foreach (int chunk in new[] { 1, 3, 8 })
                Compare(reference, await Predict(config, original, true, chunk), $"raw vs streamed, chunk={chunk}");
            Compare(reference, await Predict(config, original, true, 3, 2), "raw vs paged cache");
            foreach (var (joint, grouped) in new[] { (false, false), (true, false), (true, true) })
            {
                if (grouped && !delta.GroupedProjections) continue;
                string file = Path.Combine(temp.FullName, $"{joint}-{grouped}.gguf");
                ConvertToGguf(file, config.Shape, delta, original, joint, grouped);
                var header = await GgufHeader.ReadAsync(file, 32 << 20, false, ct);
                var checkpoint = new GgufArchive(file, header);
                foreach (int chunk in new[] { 1, 3, 8 })
                {
                    var result = await Predict(checkpoint.Config, checkpoint, true, chunk);
                    Compare(reference, result, $"raw vs GGUF {header.Tensors.Count} tensors, joint={joint}, grouped={grouped}, chunk={chunk}");
                }
            }
        }
        finally { temp.Delete(true); }

        static void Compare(List<PredictedToken> expected, List<PredictedToken> actual, string label)
        {
            double difference = expected.Zip(actual).Max(pair =>
                pair.First.Id == pair.Second.Id ? Math.Abs(pair.First.Score - pair.Second.Score) : double.PositiveInfinity);
            if (expected.Count != 3 || actual.Count != expected.Count || !(difference < 1e-4))
                throw new InvalidDataException($"Changed scores after the grouped head permutation: {difference}.");
            Console.WriteLine($"PASS {label}, error {difference:E3}");
        }

        async Task<List<PredictedToken>> Predict(DecoderConfig model, IWeights weights, bool streamed, int chunk, int page = 0)
        {
            var work = new Workload(16, chunk, ReturnToEmbedding: model.TieWordEmbeddings, InferenceOnly: true)
                { StreamWeights = streamed, AttentionPageTokens = page };
            var stages = new List<IDecoderStage>();
            try
            {
                int step = streamed ? 1 : model.NumHiddenLayers;
                for (int i = 0; i < model.NumHiddenLayers; i += step)
                {
                    var definition = new StageDefinition(model, work, new(i, step));
                    stages.Add(new DecoderStage(definition, weights, definition.PeakBytes));
                }
                await using var pipeline = new DecoderPipeline(stages);
                stages.Clear();
                var tokens = new List<PredictedToken>();
                await foreach (var token in pipeline.GenerateAsync([9, 6, 8, 41, 98, 7, 17, 15], 3, ct)) tokens.Add(token);
                return tokens;
            }
            finally
            {
                foreach (var stage in stages) await stage.DisposeAsync();
            }
        }
    }

    private static void CheckRecurrence(CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        const int steps = 7, heads = 3, channels = 4;
        using var rng = new Generator(738, CPU);
        Tensor Sample(int n) => rand([steps, heads, n], generator: rng).mul_(.8f);
        var queries = Sample(channels);
        var keys = Sample(channels);
        var values = Sample(channels);
        var rates = Sample(1).squeeze(2);
        var beta = Sample(1).squeeze(2);
        var state = zeros(heads, channels, channels);
        var result = DeltaAttention.Update(queries, keys, values, rates, beta, state, ct);
        var reference = new double[heads, channels, channels];
        double maximum = 0;
        var q = queries.data<float>();
        var k = keys.data<float>();
        var v = values.data<float>();
        var d = rates.data<float>();
        var b = beta.data<float>();
        var y = result.data<float>();
        for (int t = 0; t < steps; ++t)
        for (int h = 0; h < heads; ++h)
        for (int j = 0; j < channels; ++j)
        {
            int row = t * heads + h, start = row * channels;
            double prediction = 0, output = 0;
            for (int c = 0; c < channels; ++c)
            {
                reference[h, c, j] *= d[row];
                prediction += k[start + c] * reference[h, c, j];
            }
            for (int c = 0; c < channels; ++c)
            {
                reference[h, c, j] += k[start + c] * b[row] * (v[start + j] - prediction);
                output += q[start + c] * reference[h, c, j];
            }
            maximum = Math.Max(maximum, Math.Abs(y[start + j] - output));
        }
        if (!(maximum <= 1e-6)) throw new InvalidDataException("Incorrect delta recurrence.");
        Console.WriteLine($"PASS double-precision scalar delta reference, max error {maximum:E3}");
    }

    private static void ConvertToGguf(string path, TransformerShape source, DeltaGeometry raw, IWeights weights,
        bool joint, bool grouped)
    {
        var converted = raw with { RawParameters = false, JointProjection = joint, JointRates = joint,
            Prefix = "model.", GroupedProjections = grouped };
        var (experts, groups) = ConvertExperts(source.Experts, raw.Prefix);
        var shape = source with { Delta = converted, Storage = null, Experts = experts };
        string architecture = grouped ? "qwen3next" : experts == null ? "qwen35" : "qwen35moe";
        var tensors = WeightLayout.Enumerate(shape, new(0, shape.Layers), false).ToArray();
        using var writer = new BinaryWriter(File.Create(path), Encoding.UTF8);
        writer.Write(0x46554747);
        writer.Write(3);
        writer.Write((long)tensors.Length);
        writer.Write(experts == null ? 16L : 22L);
        Write("general.architecture"); writer.Write(8); Write(architecture);
        Write("tokenizer.ggml.tokens"); writer.Write(9); writer.Write(8); writer.Write((long)shape.Vocabulary);
        for (int i = 0; i < shape.Vocabulary; ++i) writer.Write(0L);
        Int("embedding_length", shape.Width); Int("block_count", shape.Layers);
        Int("attention.head_count", shape.Heads); Int("attention.head_count_kv", shape.KeyValueWidth / shape.HeadWidth);
        Int("attention.key_length", shape.HeadWidth); Int("rope.dimension_count", raw.RotaryChannels);
        Int("ssm.group_count", raw.KeyHeads); Int("ssm.time_step_rank", raw.ValueHeads);
        Int("ssm.state_size", raw.Channels); Int("ssm.conv_kernel", raw.Kernel);
        Int("context_length", shape.Context); Int("feed_forward_length", shape.Expansion);
        Real("attention.layer_norm_rms_epsilon", shape.Epsilon); Real("rope.freq_base", shape.Theta);
        if (experts != null)
        {
            Int("expert_count", experts.Count);
            Int("expert_used_count", experts.Selected);
            Int("expert_feed_forward_length", experts.Channels);
            Int("expert_shared_feed_forward_length", experts.SharedChannels);
            Real("expert_weights_scale", experts.Scale);
            Write(architecture + ".expert_weights_norm"); writer.Write(7); writer.Write(experts.Normalize);
        }
        long offset = 0;
        foreach (var t in tensors)
        {
            Write(GgufDecoder.Name(t.Name, true, grouped));
            writer.Write(t.Dimensions.Length);
            foreach (var dim in t.Dimensions.Reverse()) writer.Write(dim);
            writer.Write((uint)GgmlType.F32);
            writer.Write(offset);
            offset = checked((offset + t.Elements * 4 + 31) & ~31L);
        }
        foreach (var t in tensors)
        {
            while (writer.BaseStream.Position % 32 != 0) writer.Write((byte)0);
            if (groups.TryGetValue(t.Name, out var group))
            {
                foreach (string expert in group) Copy(expert);
                continue;
            }
            string key = t.Name.StartsWith("model.", StringComparison.Ordinal) ? raw.Prefix + t.Name[6..] : t.Name;
            if (!grouped && key.EndsWith("in_proj_qkvz.weight", StringComparison.Ordinal))
            {
                Copy(key.Replace("qkvz", "qkv"));
                Copy(key.Replace("qkvz", "z"));
            }
            else if (!grouped && key.EndsWith("in_proj_ba.weight", StringComparison.Ordinal))
            {
                Copy(key.Replace("ba.weight", "b.weight"));
                Copy(key.Replace("ba.weight", "a.weight"));
            }
            else Copy(key.Replace("linear_attn.decay", "linear_attn.A_log"));
        }

        void Write(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            writer.Write((long)bytes.Length);
            writer.Write(bytes);
        }

        void Int(string key, int value) { Write(architecture + "." + key); writer.Write(4); writer.Write(value); }
        void Real(string key, double value) { Write(architecture + "." + key); writer.Write(12); writer.Write(value); }

        void Copy(string name)
        {
            float[] values = ReadProjection(weights, name, raw, grouped, out int sourceRows);
            if (name.EndsWith("layernorm.weight", StringComparison.Ordinal) ||
                name.EndsWith("_norm.weight", StringComparison.Ordinal) || name == raw.Prefix + "norm.weight")
                for (int i = 0; i < values.Length; ++i) values[i] += 1;
            if (name.EndsWith("A_log", StringComparison.Ordinal))
                for (int i = 0; i < values.Length; ++i) values[i] = -MathF.Exp(values[i]);
            if (!grouped && name.Contains(".linear_attn.", StringComparison.Ordinal) &&
                !name.EndsWith(".norm.weight", StringComparison.Ordinal))
            {
                int row = values.Length / sourceRows;
                int start = name.EndsWith("conv1d.weight", StringComparison.Ordinal) ||
                    name.EndsWith("in_proj_qkv.weight", StringComparison.Ordinal) ? 2 * raw.KeyWidth * row : 0;
                int groups = name.EndsWith("out_proj.weight", StringComparison.Ordinal) ? source.Width : 1;
                int length = (values.Length - start) / groups;
                int stride = length / raw.ValueHeads, repeat = raw.ValueHeads / raw.KeyHeads;
                var copy = values.AsSpan(start).ToArray();
                for (int i = 0; i < groups; ++i)
                for (int k = 0; k < raw.KeyHeads; ++k)
                for (int v = 0; v < repeat; ++v)
                    Array.Copy(copy, length * i + (k * repeat + v) * stride,
                        values, start + length * i + (v * raw.KeyHeads + k) * stride, stride);
            }
            writer.Write(MemoryMarshal.AsBytes(values.AsSpan()));
        }
    }
}
