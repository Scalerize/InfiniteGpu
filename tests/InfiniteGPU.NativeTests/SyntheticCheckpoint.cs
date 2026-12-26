using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

/// <summary>Deterministic, data-only checkpoints shared by numerical tests.</summary>
internal abstract class SyntheticCheckpoint
{
    protected readonly List<WeightSlice> _tensors = [];

    protected void Norm(string name, int width)
    {
        Add(name + ".weight", width);
        Add(name + ".bias", width);
    }

    protected void Linear(string name, int rows, int columns)
    {
        Add(name + ".weight", rows, columns);
        Add(name + ".bias", rows);
    }

    protected void Add(string name, params long[] axes)
    {
        long count = axes.Aggregate(1L, (n, d) => checked(n * d));
        _tensors.Add(new(name, "", 0, count * sizeof(float), "F32", axes));
    }

    protected void Save(string path, string config, float scale = .16f)
    {
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "config.json"), config);
        using var random = new Generator(3921, CPU);
        using var output = File.Create(Path.Combine(path, "model.safetensors"));
        output.Write(HubClient.CompactHeader(_tensors));
        foreach (var t in _tensors)
        {
            using var value = randn(t.Dimensions, generator: random).mul_(scale);
            if (t.Dimensions.Length == 1 && !t.Name.EndsWith(".bias", StringComparison.Ordinal)) value.add_(1);
            output.Write(value.bytes);
        }
    }
}
