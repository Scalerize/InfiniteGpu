using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>One image or one group of adjacent video frames. Rows follow merge-block order.
/// A negative timestamp denotes a still image. Video timestamps are expressed in tenths of a second.</summary>
internal readonly record struct HybridVisionGrid(int Height, int Width, int Index, int Count, int Tenths,
    int TileRows = 0, int TileColumns = 0)
{
    internal int Rows => checked(Height * Width);
    internal Tensor Pack() => TileRows == 0 ? tensor(new[] { Height, Width, Index, Count, Tenths }) :
        tensor(new[] { Height, Width, Index, Count, Tenths, TileRows, TileColumns });

    internal static HybridVisionGrid Read(Tensor value)
    {
        if (value.dtype != ScalarType.Int32 || value.shape is not [5 or 7])
            throw new InvalidDataException("Invalid vision grid metadata.");
        var data = MemoryMarshal.Cast<byte, int>(value.bytes);
        var grid = new HybridVisionGrid(data[0], data[1], data[2], data[3], data[4],
            data.Length == 7 ? data[5] : 0, data.Length == 7 ? data[6] : 0);
        grid.Validate();
        return grid;
    }

    internal void Validate()
    {
        long tiles = (long)TileRows * TileColumns;
        if (TileRows < 0 || TileColumns < 0 || (TileRows == 0) != (TileColumns == 0) ||
            tiles != 0 && (tiles < 2 || Tenths != -1 || Count != tiles && Count != tiles + 1) ||
            Height < 1 || Width < 1 || (long)Height * Width > int.MaxValue || Count < 1 ||
            (uint)Index >= (uint)Count || Tenths < -1 || Tenths == -1 && Count != 1 && tiles == 0)
            throw new InvalidDataException("Invalid vision grid dimensions or timeline.");
    }
}

internal readonly record struct HybridVisionFrame(Tensor Features, HybridVisionGrid Grid);

internal interface IVisionGridEncoder
{
    int FeatureWidth { get; }
    HybridVisionBounds Bounds(bool video);
    void Embed(bool video, Action<HybridVisionFrame> consume);
    HybridVisionFrame Transform(HybridVisionFrame frame, LayerRange layers);
    Tensor Project(HybridVisionFrame frame);
}

/// <summary>Patch embedding, axial hybrid blocks and spatial merge projection can run on separate workers.</summary>
internal sealed class HybridVisionEncoder(StageContext stage, HybridVisionGeometry model, string prefix = "model.") : IVisionGridEncoder
{
    private readonly HybridStack _stack = new(stage.Weights, prefix + "vision_tower.", model.Encoder);
    public int FeatureWidth => model.Encoder.Width;
    public HybridVisionBounds Bounds(bool video) => model.MaxGrid(video, stage.Limits.MaxImagePixels,
        stage.Limits.MaxImageSide, stage.Limits.MaxVideoFrames, stage.Limits.InputGridRows);

    /// <summary>The callback borrows the current group, which is released before the next decode.</summary>
    public void Embed(bool video, Action<HybridVisionFrame> consume)
    {
        new HybridVisionInput(stage, model).Visit(video, (pixels, grid) =>
        {
            using var scope = NewDisposeScope();
            consume(Embed(pixels, grid));
        });
    }

    internal HybridVisionFrame Embed(Tensor pixels, HybridVisionGrid grid)
    {
        Validate(grid);
        return VisionPatchRows.Embed(stage, model, pixels, grid, model.Encoder.Width,
            patches => _stack.FinalNorm(stage.Weights.Linear(patches, prefix + "vision_tower.patchifier")));
    }

    public HybridVisionFrame Transform(HybridVisionFrame frame, LayerRange layers)
    {
        Validate(frame);
        var grid = frame.Grid;
        var features = _stack.Transform(frame.Features, layers, 0, null, stage.Cancellation, causal: false,
            height: grid.Height, width: grid.Width, chunkRows: stage.Limits.PrefillChunkTokens);
        return new(features, grid);
    }

    public Tensor Project(HybridVisionFrame frame)
    {
        Validate(frame);
        using var scope = NewDisposeScope();
        string root = prefix + "multi_modal_projector.";
        int groups = frame.Grid.Rows / model.Merge / model.Merge;
        var output = empty([groups, model.TextWidth], ScalarType.Float32);
        var merged = frame.Features.reshape(groups, model.Merge * model.Merge, model.Encoder.Width);
        int step = Math.Min(groups, stage.Limits.PrefillChunkTokens);
        for (int start = 0; start < groups; start += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int rows = Math.Min(step, groups - start);
            var normalized = stage.Weights.Norm(merged.narrow(0, start, rows), root + "layer_norm", model.LayerNormEpsilon);
            var hidden = stage.Weights.Linear(normalized.reshape(rows, model.MergedWidth), root + "linear_1");
            var projected = stage.Weights.Linear(Neural.Activate(hidden, model.Activation), root + "linear_2");
            output.narrow(0, start, rows).copy_(projected);
        }
        return output.MoveToOuterDisposeScope();
    }

    private void Validate(HybridVisionFrame frame)
    {
        Validate(frame.Grid);
        if (frame.Features.dtype != ScalarType.Float32 || frame.Features.shape is not [var rows, var width] ||
            rows != frame.Grid.Rows || width != model.Encoder.Width)
            throw new InvalidDataException("Invalid visual features.");
    }

    private void Validate(HybridVisionGrid grid)
    {
        grid.Validate();
        var limits = stage.Limits;
        var bound = Bounds(grid.Tenths >= 0);
        if (limits.PrefillChunkTokens < 1 || grid.Rows > bound.GroupRows || grid.Count > bound.Groups ||
            grid.Rows > model.Encoder.Positions || grid.Height % model.Merge != 0 || grid.Width % model.Merge != 0 ||
            Math.Max(grid.Height, grid.Width) > limits.MaxImageSide / model.PatchSize)
            throw new InvalidDataException("Visual grid exceeds the model or server limits.");
    }
}
