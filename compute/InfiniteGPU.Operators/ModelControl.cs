namespace InfiniteGPU.Compute.Operators;

/// <summary>State transitions belong to the caller. A dispatched region never receives a generator handle.</summary>
public enum ModelControl
{
    CreateGenerator, InitialSeed, ResetGenerator, ResetDefault, NewSeed, SetGradientMode
}

public readonly record struct ControlCall(ModelControl Operation, long? Seed = null, bool? Enabled = null);

/// <summary>Snapshot of one selected random stream and the sender's current gradient mode.</summary>
public readonly record struct ControlState(ulong Seed, ulong Position, bool Gradients);
