using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

internal sealed partial class ModelWeights
{
    private readonly record struct GroupName(string First, string Second, string? Third);
    private readonly record struct GroupShape(long Input, long First, long Second, long Third, bool Bias);
    private sealed record Group(Tensor Matrix, Tensor? Bias, long[] Parts, FusionPolicy Policy) : IDisposable
    {
        public void Dispose()
        {
            Matrix.Dispose();
            Bias?.Dispose();
        }
    }

    private readonly Dictionary<GroupName, Group?> _groups = [];
    private Dictionary<GroupShape, FusionPolicy> Fusion { get; init; } = [];

    public (Tensor, Tensor) Pair(Tensor input, string first, string second)
    {
        var group = GroupFor(new(first, second, null));
        if (group == null) return (Linear(input, first), Linear(input, second));
        var trial = group.Policy.ForRows(input.numel() / group.Matrix.size(1));
        (Tensor, Tensor) values;
        if (trial.Begin(out long start))
        {
            var combined = ProjectResident(input, group.Matrix, group.Bias);
            values = (combined.narrow(-1, 0, group.Parts[0]), combined.narrow(-1, group.Parts[0], group.Parts[1]));
        }
        else values = (Linear(input, first), Linear(input, second));
        trial.End(start);
        return values;
    }

    internal (Tensor, Tensor, Tensor) Triple(Tensor input, string first, string second, string third)
    {
        var group = GroupFor(new(first, second, third));
        if (group == null) return (Linear(input, first), Linear(input, second), Linear(input, third));
        var trial = group.Policy.ForRows(input.numel() / group.Matrix.size(1));
        (Tensor, Tensor, Tensor) values;
        if (trial.Begin(out long start))
        {
            var parts = ProjectResident(input, group.Matrix, group.Bias).split(group.Parts, -1);
            values = (parts[0], parts[1], parts[2]);
        }
        else values = (Linear(input, first), Linear(input, second), Linear(input, third));
        trial.End(start);
        return values;
    }

    /// <summary>Fuse independent branches only when their input tensors are identical.</summary>
    internal (Tensor, Tensor, Tensor) Branches(Tensor input, Tensor context, string first, string second, string third)
    {
        if (ReferenceEquals(input, context)) return Triple(input, first, second, third);
        var (left, right) = Pair(context, second, third);
        return (Linear(input, first), left, right);
    }

    private Group? GroupFor(GroupName key)
    {
        if (_deltas != null && (_deltas.ContainsKey(key.First) || _deltas.ContainsKey(key.Second) ||
            key.Third != null && _deltas.ContainsKey(key.Third))) return null;
        if (_groups.TryGetValue(key, out var cached)) return cached;
        string[] names = key.Third == null ? [key.First, key.Second] : [key.First, key.Second, key.Third];
        var weights = names.Select(name => name + ".weight").ToArray();
        var biases = names.Select(name => name + ".bias").ToArray();
        int biasCount = biases.Count(Has);
        if (biasCount != 0 && biasCount != names.Length || weights.Any(_weights.ContainsKey) || biases.Any(_weights.ContainsKey))
            return _groups[key] = null;
        var slices = weights.Select(name => archive.Resolve(prefix + name)).ToArray();
        if (slices.Any(s => s.Ggml != null || Compressed.For(s.Name) != null || Streamed(s) ||
            s.Dimensions is not [> 0, > 0] || s.Dimensions[1] != slices[0].Dimensions[1]))
            return _groups[key] = null;
        long width = slices[0].Dimensions[1];
        long[] parts = slices.Select(s => s.Dimensions[0]).ToArray();
        var bias = biasCount == 0 ? [] : biases.Select(name => archive.Resolve(prefix + name)).ToArray();
        for (int i = 0; i < bias.Length; i++)
            if (bias[i].Dimensions is not [var rows] || rows != parts[i]) throw new InvalidDataException("Invalid bias width.");

        var shape = new GroupShape(width, parts[0], parts[1], parts.Length == 3 ? parts[2] : 0, biasCount > 0);
        if (!Fusion.TryGetValue(shape, out var policy)) Fusion.Add(shape, policy = new());
        using var scope = NewDisposeScope();
        var matrix = Pack(slices, weights, [parts.Sum(), width]);
        var intercept = bias.Length == 0 ? null : Pack(bias, biases, [parts.Sum()]);
        return _groups[key] = new(matrix.DetachFromDisposeScope(), intercept?.DetachFromDisposeScope(), parts, policy);
    }

    private Tensor Pack(WeightSlice[] slices, string[] names, long[] dimensions)
    {
        // Keep a single file mapping when the original storage is contiguous. Otherwise stream directly
        // into one final tensor. Both kernel variants use views of those same bytes.
        bool contiguous = slices[0].DType == "F32" && slices[0].Offset % sizeof(float) == 0;
        long bytes = 0;
        foreach (var slice in slices)
        {
            contiguous &= slice.File == slices[0].File && slice.DType == "F32" && slice.Offset == slices[0].Offset + bytes;
            bytes = checked(bytes + slice.Length);
        }
        // The lease threshold applies to each original matrix. A synthetic
        // concatenation may cross it even though all members stay resident.
        var joined = contiguous ? slices[0] with { Length = bytes, Dimensions = dimensions } : null;
        contiguous = joined != null && !Streamed(joined);
        var result = contiguous ? Read(joined!) :
            slices.Any(Mapped) ? empty(dimensions) :
            Storage.Reserve(dimensions.Aggregate(1L, (n, d) => checked(n * d))).view(dimensions);
        long offset = 0;
        for (int i = 0; i < slices.Length; i++)
        {
            var slice = slices[i];
            var view = result.narrow(0, offset, slice.Dimensions[0]);
            if (!contiguous) Read(slice, view.view(-1));
            _weights.Add(names[i], view.DetachFromDisposeScope());
            offset += slice.Dimensions[0];
        }
        return result;
    }
}
