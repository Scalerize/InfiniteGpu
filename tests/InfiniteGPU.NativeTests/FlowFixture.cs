using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

/// <summary>Deterministic, model-independent data to test indexing, row tiling and partial checkpoints.</summary>
internal sealed class FlowFixture(FlowConfiguration config)
{
    internal string Prefix { get; } = config.UseEma ? "velocity_estimator_ema.module." : "velocity_estimator.";

    internal void Write(string directory, int? only = null, bool pack = false)
    {
        var entries = Entries(pack).Where(x => only == null || x.Block == only).ToArray();
        using var output = File.Create(Path.Combine(directory, "model.safetensors"));
        output.Write(HubClient.CompactHeader(entries.Select(e => e.Slice).ToArray()));
        foreach (var item in entries)
        {
            using var generator = new Generator(item.Seed, CPU);
            using var scope = NewDisposeScope();
            var value = randn(item.Slice.Dimensions, generator: generator);
            if (item.Slice.Dimensions.Length == 1) value.mul_(.12).add_(item.Slice.Name.EndsWith(".scale") ? 1 : 0);
            else value.mul_(.5 / Math.Sqrt(item.Slice.Dimensions[^1]));
            output.Write(value.bytes);
        }
    }

    private sealed record Entry(int Block, WeightSlice Slice, ulong Seed);

    private List<Entry> Entries(bool pack)
    {
        var entries = new List<Entry>();
        int block = 0;
        int hidden = config.HiddenSize;
        int channels = checked(config.PatchSize * config.DimLatent);
        int expansion = checked(hidden * 2);
        int times = config.TimeStartTokens + config.TimeEndTokens + config.TimeDeltaTokens;

        void Add(string name, params long[] dimensions)
        {
            var bytes = dimensions.Aggregate((long)sizeof(float), (n, d) => checked(n * d));
            var slice = new WeightSlice(Prefix + name, "", 0, bytes, "F32", dimensions);
            entries.Add(new(block, slice, (ulong)entries.Count + 37));
        }

        void Linear(string name, int rows, int columns)
        {
            Add(name + ".weight", rows, columns);
            Add(name + ".bias", rows);
        }

        void Time(string name, int rows)
        {
            if (rows == 0) return;
            string path = "time_embedder_dict." + name;
            Add(path + ".freqs", 8);
            Linear(path + ".mlp.0", hidden, 16);
            Linear(path + ".mlp.2", hidden, hidden);
        }

        Add("pos_mtx", config.NumLatent / config.PatchSize, hidden);
        if (times != 0) Add("cond_pos_mtx", times, hidden);
        Linear("z_proj", hidden, channels);
        Linear("cond_embedder.y_proj.fc1", hidden, config.DimCondition);
        Linear("cond_embedder.y_proj.fc2", hidden, hidden);
        Time("time_start", config.TimeStartTokens);
        Time("time_end", config.TimeEndTokens);
        Time("time_delta", config.TimeDeltaTokens);

        for (int i = 0; i < config.NumSharedBlocks; ++i)
        {
            block = i + 1;
            var p = $"shared_blocks.{i}.";
            Add(p + "attn_scale", hidden);
            Add(p + "mlp_scale", hidden);
            Add(p + "norm1.scale", hidden);
            Add(p + "norm2.scale", hidden);
            Linear(p + "attn.linear_qkv", 3 * hidden, hidden);
            Add(p + "attn.rmsnorm_q.scale", hidden);
            Add(p + "attn.rmsnorm_k.scale", hidden);
            Linear(p + "attn.linear_out", hidden, hidden);
            Add(p + "mlp.w1.weight", expansion, hidden);
            Linear(p + "mlp.w2", hidden, expansion);
            Add(p + "mlp.w3.weight", expansion, hidden);
            if (pack)
            {
                var third = entries[^1];
                entries.RemoveAt(entries.Count - 1);
                entries.Insert(entries.Count - 2, third);
            }
        }

        block = config.NumSharedBlocks + 1;
        Add("modality_final_layers.0.norm.scale", hidden);
        Linear("modality_final_layers.0.linear", channels, hidden);
        return entries;
    }
}
