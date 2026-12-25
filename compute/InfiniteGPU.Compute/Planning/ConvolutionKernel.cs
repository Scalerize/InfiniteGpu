using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Planning;

public enum KernelLayout { OutputInputSpatial, OutputSpatialInput, SpatialInputOutput }

/// <summary>Bind the channel axes by geometry. The same operation may be an input, intermediate or output projection.</summary>
public sealed record ConvolutionKernel(string Module, KernelLayout Layout, bool Bias)
{
    public bool Owns(string name) => name.StartsWith(Module, StringComparison.Ordinal) &&
        (name.AsSpan(Module.Length) is ".weight" || Bias && name.AsSpan(Module.Length) is ".bias");

    internal bool Valid(string scope) => !string.IsNullOrEmpty(Module) && !Module.Any(char.IsControl) &&
        Module.StartsWith(scope, StringComparison.Ordinal) && Enum.IsDefined(Layout);

    public long[] Permutation(int rank) => Layout switch
    {
        KernelLayout.OutputInputSpatial => Enumerable.Range(0, rank).Select(i => (long)i).ToArray(),
        KernelLayout.OutputSpatialInput => [0, rank - 1, .. Enumerable.Range(1, rank - 2).Select(i => (long)i)],
        KernelLayout.SpatialInputOutput => [rank - 1, rank - 2, .. Enumerable.Range(0, rank - 2).Select(i => (long)i)],
        _ => throw new InvalidDataException("Invalid kernel layout.")
    };

    internal static KernelLayout? Match(ReadOnlySpan<long> shape, long input, long output, ReadOnlySpan<long> spatial)
    {
        if (spatial.Length is < 1 or > 3 || shape.Length != spatial.Length + 2 || input < 1 || output < 1) return null;
        if (shape[0] == output && shape[1] == input && shape[2..].SequenceEqual(spatial))
            return KernelLayout.OutputInputSpatial;
        if (shape[0] == output && shape[^1] == input && shape[1..^1].SequenceEqual(spatial))
            return KernelLayout.OutputSpatialInput;
        if (shape[^1] == output && shape[^2] == input && shape[..^2].SequenceEqual(spatial))
            return KernelLayout.SpatialInputOutput;
        return null;
    }

    internal static ConvolutionKernel? Find(IReadOnlyDictionary<string, WeightSlice> source, string scope,
        int input, int output, ReadOnlySpan<long> spatial)
    {
        ConvolutionKernel? result = null;
        foreach (var (name, tensor) in source)
        {
            if (tensor.Dimensions.Length != spatial.Length + 2 || !name.StartsWith(scope, StringComparison.Ordinal) ||
                !name.EndsWith(".weight", StringComparison.Ordinal) ||
                Match(tensor.Dimensions, input, output, spatial) is not { } layout) continue;
            if (result != null) throw new InvalidDataException("Ambiguous convolution. The graph must identify its weights.");
            string module = name[..^7];
            bool bias = source.TryGetValue(module + ".bias", out var vector);
            if (bias && !vector!.Dimensions.AsSpan().SequenceEqual([(long)output]))
                throw new InvalidDataException("Invalid convolution bias.");
            result = new(module, layout, bias);
        }
        return result;
    }
}
