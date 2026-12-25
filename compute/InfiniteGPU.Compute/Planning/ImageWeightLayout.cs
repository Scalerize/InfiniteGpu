namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    public ImageWeightLayout? ImageLayout { get; init; }
}

/// <summary>Source conventions for checkpoints stored as flat tensor tables. The
/// transformed worker checkpoint uses the same keys as the corresponding image tower.</summary>
public enum ImageWeightLayout : byte
{
    Residual,
    Depthwise,
    Window,
    Patch,
    Mobile,
    Inverted,
    Expanded
}
