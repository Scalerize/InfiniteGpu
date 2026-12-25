using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

/// <summary>Temporal patch projection and two-axis RoPE over a local or full raster.</summary>
internal sealed partial class AxialPatchTower(StageContext stage, AxialTowerGeometry tower)
{
    private const string Root = GatedDecoderGeometry.Vision;
    private readonly ModelWeights _weights = stage.Weights;

    private HybridVisionGrid Native => new(tower.PosEmbHeight, tower.PosEmbWidth, 0, 1, -1);

    internal void Photo(Action<Tensor, HybridVisionGrid> consume)
    {
        using var scope = NewDisposeScope();
        var (pixels, grid) = ReadPhoto();
        consume(pixels.expand(tower.PatchTemporal, -1, -1, -1), grid);
    }

    // Drop the decoded bitmap before attention begins. The normalized pixels are
    // borrowed until the consumer has finished projecting the temporal patch.
    private (Tensor Pixels, HybridVisionGrid Grid) ReadPhoto()
    {
        var processor = AxialProcessor.Load(stage.Model);
        var shape = processor.Apply(tower);
        var decoder = new ImageProcessor(stage, Configuration.ReadOrDefault<ImageSettings>(processor.Image));
        using var stream = File.OpenRead(Path.Combine(stage.Directory, "input.image"));
        using var source = decoder.Decode(stream);
        var (height, width) = shape.ImageSize(source.Height, source.Width, stage.Limits.MaxImagePixels,
            stage.Limits.MaxImageSide);
        var grid = new HybridVisionGrid(height / tower.PatchSize, width / tower.PatchSize, 0, 1, -1);
        if (grid.Rows > stage.Limits.InputGridRows) throw new InvalidDataException("Image exceeds its reserved patch grid.");
        return (decoder.Process(source, width, targetHeight: height), grid);
    }

    internal Tensor Input()
    {
        using var scope = NewDisposeScope();
        var processor = AxialProcessor.Load(stage.Model);
        int grid = tower.PosEmbWidth, patch = tower.PatchSize;
        var decoder = new ImageProcessor(stage, Configuration.ReadOrDefault<ImageSettings>(processor.Image));
        var pixels = decoder.Load(checked(grid * patch));
        return Embed(pixels.expand(tower.PatchTemporal, -1, -1, -1), Native).MoveToOuterDisposeScope();
    }

    internal Tensor Embed(Tensor pixels, HybridVisionGrid grid)
    {
        using var scope = NewDisposeScope();
        int patch = tower.PatchSize;
        var patches = pixels.view(tower.PatchTemporal, 3, grid.Height, patch, grid.Width, patch)
            .permute(2, 4, 0, 1, 3, 5).reshape(grid.Rows, tower.Channels);
        var embeddings = _weights.Linear(patches, Root + "patch_embedder.patch_embedding");
        var positions = _weights[Root + "patch_embedder.position_embedding_table.weight"];
        // The checkpoint's interpolation grid passes width before height. At the
        // learned resolution the half-pixel interpolation is exactly the identity.
        var table = AxialGrid.Positions(positions, tower.PosEmbWidth, grid.Width, grid.Height);
        return _weights.Norm(embeddings.add_(table), Root + "ln_pre", tower.LayerNormEps).MoveToOuterDisposeScope();
    }

    internal Tensor Encode(Tensor patches) => Encode(patches, Native);

    internal Tensor Encode(Tensor patches, HybridVisionGrid grid)
    {
        if (patches.dtype != ScalarType.Float32 || patches.shape is not [var rows, var width] ||
            rows != grid.Rows || width != tower.HiddenSize || rows > (stage.Limits.InputGridRows > 0 ? stage.Limits.InputGridRows : tower.Patches) ||
            grid.Height % tower.MergeSize != 0 || grid.Width % tower.MergeSize != 0)
            throw new InvalidDataException("Incorrect axial patch activation.");
        using var scope = NewDisposeScope();
        var hidden = patches;
        int first = Math.Max(0, stage.Start - 1), end = Math.Min(stage.End - 1, tower.NumHiddenLayers);
        if (first < end)
        {
            var rotation = new AxialRotation(tower.HiddenSize / tower.NumAttentionHeads, tower.RopeParameters.RopeTheta,
                1, grid.Height, grid.Width, patches, reverseAxes: true, offset: 1);
            for (int i = first; i < end; i++)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                var next = Block(hidden, i, rotation, grid);
                hidden.Dispose();
                hidden = next;
            }
        }
        if (!stage.Runs(tower.NumHiddenLayers + 1))
            return ReferenceEquals(hidden, patches) ? hidden : hidden.MoveToOuterDisposeScope();
        var normalized = _weights.Norm(hidden, Root + "ln_post", tower.LayerNormEps);
        int group = tower.MergeSize;
        var folded = normalized.view(grid.Height / group, group, grid.Width / group, group, tower.HiddenSize)
            .permute(0, 2, 4, 1, 3).reshape(grid.Rows / group / group, -1);
        return Project(folded).MoveToOuterDisposeScope();
    }

    private Tensor Project(Tensor folded)
    {
        using var scope = NewDisposeScope();
        int tokens = checked((int)folded.size(0)), tile = stage.Limits.PrefillChunkTokens;
        Tensor? result = null;
        for (int first = 0; first < tokens; first += tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var stripe = NewDisposeScope();
            int count = Math.Min(tile, tokens - first);
            var a = Gelu(folded.narrow(0, first, count), "model.vision_adapter.fc1");
            var b = Gelu(a, "model.vision_adapter.fc2");
            var output = _weights.Linear(b, "model.vision_projection");
            result ??= empty([tokens, output.size(1)], output.dtype).MoveToOuterDisposeScope();
            result.narrow(0, first, count).copy_(output);
        }
        return result!.MoveToOuterDisposeScope();
    }

    private Tensor Gelu(Tensor input, string name)
    {
        using var scope = NewDisposeScope();
        return _weights.Linear(input, name).gelu().MoveToOuterDisposeScope();
    }

    private Tensor Block(Tensor hidden, int index, AxialRotation rotation, HybridVisionGrid grid)
    {
        using var scope = NewDisposeScope();
        string root = Root + $"layers.{index}.";
        bool local = tower.LayerTypes[index] == "window_attention";
        var residual = Attention(hidden, root, rotation, grid, local);
        int tile = tower.FeedForwardRows(grid.Rows, stage.Limits.PrefillChunkTokens, local);
        for (int first = 0; first < grid.Rows; first += tile)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var stripe = NewDisposeScope();
            var view = residual.narrow(0, first, Math.Min(tile, grid.Rows - first));
            var input = _weights.Norm(view, root + "norm2", tower.LayerNormEps);
            var inner = Gelu(input, root + "mlp.fc1");
            view.add_(_weights.Linear(inner, root + "mlp.fc2"));
        }
        return residual.MoveToOuterDisposeScope();
    }
}
