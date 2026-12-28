using System.Buffers.Binary;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Compute the state change once, outside compilation and network retries.</summary>
public static class ModelControls
{
    public static ControlState Apply(ControlCall call, ControlState current)
    {
        if (call is { Operation: ModelControl.SetGradientMode, Seed: null, Enabled: bool enabled })
            return current with { Gradients = enabled };
        if (call.Enabled.HasValue) throw Invalid();
        return call.Operation switch
        {
            ModelControl.InitialSeed when call.Seed == null => current,
            ModelControl.CreateGenerator when call.Seed == null => current with { Position = 0 },
            ModelControl.CreateGenerator or ModelControl.ResetGenerator or ModelControl.ResetDefault
                when call.Seed is long requested => current with { Seed = unchecked((ulong)requested), Position = 0 },
            ModelControl.NewSeed when call.Seed == null => current with { Seed = FreshSeed(), Position = 0 },
            _ => throw Invalid()
        };
    }

    private static ulong FreshSeed()
    {
        Span<byte> data = stackalloc byte[sizeof(ulong)];
        RandomNumberGenerator.Fill(data);
        return BinaryPrimitives.ReadUInt64LittleEndian(data);
    }

    private static InvalidDataException Invalid() => new("Invalid model state transition.");
}
