using System.Buffers.Binary;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Small frequency tables shared by every attention stage. Read only the
/// assigned slices, leaving the server's model inspection independent of payloads.</summary>
public static class RotaryWeights
{
    internal const string Short = "rope_factors_short.weight";
    internal const string Long = "rope_factors_long.weight";
    internal const int Count = 2;

    public static bool Includes(string name) => name is Short or Long;

    internal static TensorShape Describe(string name, TransformerShape model) =>
        new(name, [model.RotaryChannels / 2]) { Auxiliary = true, StorageType = "F32" };

    public static RotaryFactors? Read(TransformerShape model, IWeights weights)
    {
        if (model.Scaling is not { Stored: true }) return null;
        var factors = new RotaryFactors(Table(Short), Table(Long));
        factors.Validate();
        return factors;

        double[] Table(string name)
        {
            var slice = weights.Resolve(name);
            slice.Validate(Describe(name, model));
            using var handle = File.OpenHandle(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read);
            var result = new double[model.RotaryChannels / 2];
            Span<byte> buffer = stackalloc byte[1024];
            for (int i = 0; i < result.Length;)
            {
                int count = Math.Min(result.Length - i, buffer.Length / sizeof(float));
                TensorFile.ReadExactly(handle, buffer[..(count * sizeof(float))], checked(slice.Offset + (long)i * sizeof(float)));
                for (int j = 0; j < count; j++)
                    result[i++] = BinaryPrimitives.ReadSingleLittleEndian(buffer[(j * sizeof(float))..]);
            }
            return result;
        }
    }
}
