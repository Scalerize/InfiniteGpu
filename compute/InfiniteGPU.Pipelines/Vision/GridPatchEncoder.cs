using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Temporal convolution, axial attention and spatial token merging with a shared grid layout.</summary>
internal sealed class GridPatchEncoder(StageContext stage, GridPrompt model) : IVisionGridEncoder
{
    private readonly AxialAttention _attention = new(stage, model.Heads);
    private ModelWeights Weights => stage.Weights;
    public int FeatureWidth => model.Width;
    public HybridVisionBounds Bounds(bool video) => model.MaxGrid(video, stage.Limits.MaxImagePixels,
        stage.Limits.MaxImageSide, Math.Min(stage.Limits.MaxVideoFrames, stage.Limits.VideoFramesPerPrompt),
        stage.Limits.InputGridRows);

    public void Embed(bool video, Action<HybridVisionFrame> consume)
    {
        using var scope = NewDisposeScope();
        string key = model.Vision + "patch_embed.proj";
        var kernel = Weights[key + ".weight"];
        if (model.ChannelsLast) kernel = kernel.permute(0, 4, 1, 2, 3);
        var weight = kernel.reshape(model.Width, model.PatchWidth);
        var bias = Weights[key + ".bias"];
        var positions = Weights[model.Vision + "pos_embed.weight"];
        new HybridVisionInput(stage, model, stage.Limits.VideoFramesPerPrompt).Visit(video, (pixels, grid) =>
        {
            using var frame = NewDisposeScope();
            Validate(grid);
            var result = VisionPatchRows.Embed(stage, model, pixels, grid, model.Width,
                patches => Weights.Linear(patches, weight, bias));
            GridInterpolation.Add(result.Features, positions, model.Side, grid.Height, grid.Width, model.Merge, stage.Cancellation);
            consume(result);
        });
    }

    public HybridVisionFrame Transform(HybridVisionFrame frame, LayerRange layers)
    {
        layers.Validate(model.Layers);
        Validate(frame);
        using var scope = NewDisposeScope();
        var hidden = frame.Features;
        var grid = frame.Grid;
        var rotation = new AxialRotation(model.Width / model.Heads, model.Theta, model.Merge,
            grid.Height, grid.Width, hidden);
        for (int layer = layers.Start; layer < layers.End; ++layer)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            string root = FormattableString.Invariant($"{model.Vision}blocks.{layer}.");
            var next = Attend(hidden, rotation, root);
            if (layer > layers.Start) hidden.Dispose();
            hidden = next;
            for (int row = 0; row < grid.Rows;)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var stripe = NewDisposeScope();
                int count = Math.Min(stage.Limits.PrefillChunkTokens, grid.Rows - row);
                var target = hidden.narrow(0, row, count);
                var x = Weights.Norm(target, root + "norm2", model.Epsilon);
                var middle = Neural.Activate(Weights.Linear(x, root + "mlp.linear_fc1"), model.Activation);
                target.add_(Weights.Linear(middle, root + "mlp.linear_fc2"));
                row += count;
            }
        }
        return new(hidden.MoveToOuterDisposeScope(), grid);
    }

    private Tensor Attend(Tensor hidden, AxialRotation rotation, string root)
    {
        using var scope = NewDisposeScope();
        var normalized = Weights.Norm(hidden, root + "norm1", model.Epsilon);
        var output = empty_like(normalized);
        _attention.Attend(normalized, output, rotation, root + "attn.");
        return Weights.Linear(output, root + "attn.proj").add_(hidden).MoveToOuterDisposeScope();
    }

    public Tensor Project(HybridVisionFrame frame)
    {
        Validate(frame);
        using var scope = NewDisposeScope();
        string root = model.Vision + "merger.";
        int area = model.Merge * model.Merge;
        int rows = frame.Grid.Rows / area;
        var output = empty([rows, model.TextWidth], ScalarType.Float32);
        for (int first = 0; first < rows;)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int count = Math.Min(rows - first, stage.Limits.PrefillChunkTokens);
            var data = frame.Features.narrow(0, first * area, count * area);
            var group = Weights.Norm(data, root + "norm", model.Epsilon).view(count, model.MergedWidth);
            var hidden = nn.functional.gelu(Weights.Linear(group, root + "linear_fc1"));
            output.narrow(0, first, count).copy_(Weights.Linear(hidden, root + "linear_fc2"));
            first += count;
        }
        return output.MoveToOuterDisposeScope();
    }

    private void Validate(HybridVisionFrame frame)
    {
        Validate(frame.Grid);
        if (frame.Features.dtype != ScalarType.Float32 || frame.Features.shape is not [var rows, var width] ||
            rows != frame.Grid.Rows || width != model.Width)
            throw new InvalidDataException("Invalid grid feature dimensions.");
    }

    private void Validate(HybridVisionGrid grid)
    {
        grid.Validate();
        var limits = stage.Limits;
        var bounds = Bounds(grid.Tenths >= 0);
        if (limits.PrefillChunkTokens <= 0 || grid.TileRows != 0 || grid.Rows > bounds.GroupRows ||
            grid.Count > bounds.Groups || grid.Height % model.Merge != 0 || grid.Width % model.Merge != 0 ||
            Math.Max(grid.Height, grid.Width) > limits.MaxImageSide / model.PatchSize)
            throw new InvalidDataException("Unexpected source grid.");
    }
}
