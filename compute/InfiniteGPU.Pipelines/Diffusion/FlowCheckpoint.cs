using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

/// <summary>A one-way transport of the integrator's live state at a noise threshold.
/// The receiver derives the expected clock and tensor count from its local schedule.</summary>
internal sealed class FlowCheckpoint(int iteration, int count, int[] schedule)
{
    internal int Iteration => iteration;
    private readonly int[] _descriptor = [DenoisingStack.ExpertVersion, .. schedule];

    internal Tensor[] Read(ActivationStream input, ReadOnlySpan<ActivationLimit> conditioning, long[] shape)
    {
        if (shape.Length != 5 || shape[0] != 1 || shape.Any(dim => dim < 1))
            throw new InvalidDataException("Invalid video volume shape.");
        var latent = ActivationLimit.Floats(5, checked(shape[2] * shape[3] * shape[4]), shape[1]);
        var limits = new ActivationLimit[checked(conditioning.Length + count + 1)];
        conditioning.CopyTo(limits);
        limits.AsSpan(conditioning.Length, count).Fill(latent);
        limits[^1] = ActivationLimit.Integers(_descriptor.Length);
        var values = input.ReadBounded(limits);
        using var proof = values[^1];
        if (!MemoryMarshal.Cast<byte, int>(proof.bytes).SequenceEqual(_descriptor))
            throw new InvalidDataException("Mismatched flow checkpoint schedule.");
        foreach (var volume in values.AsSpan(conditioning.Length, count))
            if (!volume.shape.AsSpan().SequenceEqual(shape))
                throw new InvalidDataException("Mismatched flow checkpoint volume.");
        return values[..^1];
    }

    internal Tensor[] Pack(ReadOnlySpan<Tensor> conditioning, Tensor[] history)
    {
        if (history.Length != count) throw new InvalidDataException("Mismatched flow checkpoint history.");
        var values = new Tensor[checked(conditioning.Length + count + 1)];
        for (int i = 0; i < conditioning.Length; ++i) values[i] = conditioning[i].alias();
        history.CopyTo(values, conditioning.Length);
        values[^1] = tensor(_descriptor, dtype: ScalarType.Int32, device: CPU);
        return values;
    }
}
