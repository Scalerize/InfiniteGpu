using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed partial record VisionConfiguration
{
    internal static VisionConfiguration FromGrid(AxialImageGeometry grid, double epsilon, string activation) => new()
    {
        ModelType = grid.Rotary ? AxialImageGeometry.Implementation : AxialImageGeometry.Learned,
        InterpolateAntialias = grid.PositionTable?.Antialias == true,
        AxialImage = grid,
        HiddenSize = grid.Channels,
        HiddenAct = activation,
        LayerNormEps = epsilon,
        NumAttentionHeads = grid.Heads,
        NumHiddenLayers = grid.Levels[^1],
        NumRegisterTokens = grid.Registers,
        OutIndices = grid.Levels
    };
}
