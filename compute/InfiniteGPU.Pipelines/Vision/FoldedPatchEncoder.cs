using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Processes the thumbnail and each crop independently, keeping one set of image features alive.</summary>
internal sealed class FoldedPatchEncoder(StageContext stage, FoldedPatches model) : IVisionGridEncoder
{
    private readonly ClipBlocks _blocks = new(stage.Weights, stage.Limits.PrefillChunkTokens, stage.Cancellation);
    private readonly ClipTower _tower = new()
    {
        HiddenSize = model.Width, NumAttentionHeads = model.Heads, HiddenAct = model.Activation,
        LayerNormEps = model.Epsilon, NumHiddenLayers = model.Layers, PatchSize = model.Patch
    };
    private ModelWeights Weights => stage.Weights;
    public int FeatureWidth => model.Width;

    public HybridVisionBounds Bounds(bool video)
    {
        if (video) throw new InvalidDataException("This input requires a still image.");
        var limits = stage.Limits;
        return model.MaxGrid(limits.MaxImagePixels, limits.MaxImageSide,
            new(limits.InputGridRows, limits.InputGridGroups, limits.InputGridTotalRows));
    }

    public void Embed(bool video, Action<HybridVisionFrame> consume)
    {
        var bounds = Bounds(video);
        var config = Configuration.ReadOrDefault<Processor>(stage.Model, "processor_config.json");
        var settings = config.ImageProcessor ?? Configuration.ReadOrDefault<ImageSettings>(stage.Model, "preprocessor_config.json");
        if (settings.DoCenterCrop || !settings.DoResize ||
            settings.DoNormalize && (settings.ImageMean is not { Length: 3 } || settings.ImageStd is not { Length: 3 } ||
                settings.ImageMean.Any(v => !float.IsFinite(v)) || settings.ImageStd.Any(v => !float.IsFinite(v) || v <= 0)) ||
            settings.DoRescale && !float.IsFinite(settings.RescaleFactor))
            throw new InvalidDataException("Invalid patch processor.");
        var processor = new ImageProcessor(stage, settings);
        using var input = File.OpenRead(Path.Combine(stage.Directory, "input.image"));
        using var source = processor.Decode(input);
        var grid = model.Sampling.Select(source.Height, source.Width, stage.Limits.MaxImagePixels, stage.Limits.MaxImageSide);
        if (!bounds.Contains(model.Measure(grid)))
            throw new InvalidDataException("Image exceeds its reserved patch grid.");
        if (grid.Tiles > 1)
        {
            int side = model.Sampling.TileSize;
            var target = new SKImageInfo(checked(side * grid.Columns), checked(side * grid.Rows),
                SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var canvas = ImageResampler.Resize(source, target, settings.Resample, stage.Cancellation);
            for (int i = 0; i < grid.Tiles; ++i)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                int x = i % grid.Columns * side, y = i / grid.Columns * side;
                using var crop = new SKBitmap();
                if (!canvas.ExtractSubset(crop, new(x, y, x + side, y + side)))
                    throw new InvalidDataException("Invalid image tile.");
                Encode(crop, side, side, i);
            }
        }
        if (grid.Tiles == 1 || grid.Thumbnail) Encode(source, grid.Width, grid.Height, grid.Count - 1);

        void Encode(SKBitmap image, int width, int height, int index)
        {
            using var scope = NewDisposeScope();
            var dimensions = new HybridVisionGrid(height / model.Patch, width / model.Patch, index, grid.Count, -1,
                grid.Tiles > 1 ? grid.Rows : 0, grid.Tiles > 1 ? grid.Columns : 0);
            var pixels = processor.Process(image, width, targetHeight: height);
            consume(Embed(pixels, dimensions));
        }
    }

    private sealed record Processor { public ImageSettings? ImageProcessor { get; init; } }

    internal HybridVisionFrame Embed(Tensor pixels, HybridVisionGrid grid)
    {
        Validate(grid);
        using var scope = NewDisposeScope();
        int patch = model.Patch;
        var rows = pixels.view(3, grid.Height, patch, grid.Width, patch).permute(1, 3, 2, 4, 0)
            .reshape(grid.Rows, checked(3 * patch * patch));
        var x = Weights.Linear(rows, model.Stem + "embeddings.patch_embedding");
        var positions = Weights[model.Stem + "embeddings.position_embedding.weight"];
        GridPositions.Add(x, positions, model.PositionSide, grid.Height, grid.Width, stage.Cancellation);
        return new(x.MoveToOuterDisposeScope(), grid);
    }

    public HybridVisionFrame Transform(HybridVisionFrame frame, LayerRange layers)
    {
        Validate(frame.Grid, frame.Features);
        using var scope = NewDisposeScope();
        var x = frame.Features.unsqueeze(0);
        for (int i = layers.Start; i < layers.End; ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            var next = _blocks.Layer(x, model.Stem + $"encoder.layers.{i}", _tower);
            x.Dispose();
            x = next;
        }
        return new(x.squeeze(0).MoveToOuterDisposeScope(), frame.Grid);
    }

    public Tensor Project(HybridVisionFrame frame)
    {
        var grid = frame.Grid;
        Validate(grid, frame.Features);
        using var scope = NewDisposeScope();
        int merge = model.Merge;
        var normalized = Weights.Norm(frame.Features, model.Stem + "post_layernorm", model.Epsilon);
        int height = grid.Height / merge, width = grid.Width / merge;
        var folded = normalized.view(height, merge, width, merge, model.Width)
            .permute(0, 2, 1, 3, 4).reshape(height * width, -1);
        var result = empty(height * width, model.TextWidth, ScalarType.Float32);
        for (int start = 0; start < height * width; start += stage.Limits.PrefillChunkTokens)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int count = Math.Min(stage.Limits.PrefillChunkTokens, height * width - start);
            var x = folded.narrow(0, start, count);
            if (model.Normalize) x = Weights.Norm(x, model.Projector + ".layer_norm", model.ProjectorEpsilon);
            var hidden = Neural.Activate(Weights.Linear(x, model.Projector + ".linear_1"), model.ProjectorActivation);
            result.narrow(0, start, count).copy_(Weights.Linear(hidden, model.Projector + ".linear_2"));
        }
        return result.MoveToOuterDisposeScope();
    }

    private void Validate(HybridVisionGrid grid, Tensor? features = null)
    {
        grid.Validate();
        var limits = stage.Limits;
        var sampling = model.Sampling;
        int maximum = sampling.MaxTokens;
        if (grid.TileRows > 0)
        {
            int count = checked(grid.TileRows * grid.TileColumns);
            if (count < sampling.MinTiles || count > sampling.MaxTiles ||
                (long)count + (sampling.Thumbnail ? 1 : 0) != grid.Count)
                throw new InvalidDataException("Incompatible tile layout.");
            if (grid.Index < count)
            {
                if (grid.Width != grid.Height || grid.Width != sampling.TileSize / model.Patch)
                    throw new InvalidDataException("Invalid image tile shape.");
                maximum = sampling.TileTokens;
            }
        }
        if (grid.Tenths != -1 || limits.PrefillChunkTokens < 1 ||
            grid.Height % model.Merge != 0 || grid.Width % model.Merge != 0 ||
            grid.Rows / model.Merge / model.Merge > maximum ||
            Math.Max(grid.Height, grid.Width) > limits.MaxImageSide / model.Patch ||
            grid.Rows > limits.MaxImagePixels / model.Patch / model.Patch ||
            features is not null && (features.dtype != ScalarType.Float32 ||
                !features.shape.AsSpan().SequenceEqual([(long)grid.Rows, model.Width])))
            throw new InvalidDataException("Invalid visual features or patch count.");
    }
}
