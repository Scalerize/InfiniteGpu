using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record PatchDetectionConfiguration
{
    public required PatchDetectionGeometry PatchDetection { get; init; }
    public string HiddenAct { get; init; } = "gelu";
    public double LayerNormEps { get; init; } = 1e-12;
    [JsonPropertyName("id2label")] public Dictionary<int, string>? Labels { get; init; }
}

/// <summary>Image patches and learned object queries attend to the same sequence.
/// Interpolate only the spatial positions, leaving CLS and object positions unchanged.</summary>
internal sealed class PatchDetector(StageContext stage, PatchDetectionConfiguration config)
{
    private static readonly JsonSerializerOptions Names = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static readonly ImageSettings Defaults = new()
    {
        ImageMean = [.485f, .456f, .406f], ImageStd = [.229f, .224f, .225f], Resample = 2
    };
    private readonly PatchDetectionGeometry _model = config.PatchDetection;
    private readonly ModelWeights _weights = stage.Weights;

    internal PipelineReply Run()
    {
        using var scope = NewDisposeScope();
        var (extent, state) = Encode();
        if (!stage.Last)
        {
            using var output = new ActivationStream(stage, true);
            output.Write(extent, state);
            return new(Format: "igpa");
        }
        var (logits, boxes) = Predict(state);
        return DetectionHead.Report(stage, config.Labels, extent[0].item<int>(), extent[1].item<int>(), logits, boxes);
    }

    internal (Tensor Logits, Tensor Boxes) Predict(Tensor queries)
    {
        using var scope = NewDisposeScope();
        var hidden = _weights.Norm(queries, _model.Root + "layernorm", config.LayerNormEps);
        var (logits, boxes) = DetectionHead.Predict(_weights, hidden, _model.ClassLayers, _model.BoxLayers);
        return (logits.MoveToOuterDisposeScope(), boxes.MoveToOuterDisposeScope());
    }

    internal (Tensor Extent, Tensor State) Encode()
    {
        _model.Validate();
        if (stage.Start < 0 || stage.Start >= _model.Blocks || stage.End <= stage.Start ||
            stage.Last != stage.Runs(_model.Blocks - 1))
            throw new InvalidDataException("Invalid object detector partition.");
        using var scope = NewDisposeScope();
        var resize = _model.Resize;
        var settings = Defaults;
        string processor = Path.Combine(stage.Model, "preprocessor_config.json");
        if (File.Exists(processor))
        {
            using var stream = File.OpenRead(processor);
            using var metadata = JsonDocument.Parse(stream);
            var source = metadata.RootElement;
            resize = resize.WithProcessor(source);
            if (stage.First)
            {
                var input = source.Deserialize<ImageSettings>(Names) ?? throw new InvalidDataException("Invalid image processor.");
                settings = input with
                {
                    Resample = source.TryGetProperty("resample", out _) ? input.Resample : Defaults.Resample,
                    ImageMean = source.TryGetProperty("image_mean", out _) ? input.ImageMean : Defaults.ImageMean,
                    ImageStd = source.TryGetProperty("image_std", out _) ? input.ImageStd : Defaults.ImageStd
                };
            }
        }
        var (extent, state) = stage.First ? Project(resize, settings) : Restore(resize);
        int height = extent[2].item<int>(), width = extent[3].item<int>();
        var tower = new VisionTransformer(stage, new VisionConfiguration
        {
            ModelType = "vit", HiddenSize = _model.Width, NumAttentionHeads = _model.Heads,
            NumHiddenLayers = _model.Layers, HiddenAct = config.HiddenAct, LayerNormEps = config.LayerNormEps
        }, _model.Root);
        for (int i = Math.Max(0, stage.Start - 1); i < _model.Layers && stage.Runs(i + 1); ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            var next = tower.Block(state, i);
            state.Dispose();
            state = next;
            if (i + 1 == _model.Layers)
            {
                var queries = state.narrow(1, state.size(1) - _model.Queries, _model.Queries).clone();
                state.Dispose();
                state = queries;
            }
            else if (_model.Positions != null)
                AddPositions(state, _weights[_model.LayerPositions(i)], height, width);
        }
        return (extent.MoveToOuterDisposeScope(), state.MoveToOuterDisposeScope());
    }

    private (Tensor Extent, Tensor State) Project(PatchDetectionResize resize, ImageSettings settings)
    {
        using var scope = NewDisposeScope();
        var processor = new ImageProcessor(stage, settings);
        Tensor pixels;
        using (var stream = File.OpenRead(Path.Combine(stage.Directory, "input.image")))
        using (var source = processor.Decode(stream))
        {
            var size = resize.Resolve(source.Height, source.Width, stage.Limits.MaxImagePixels, stage.Limits.MaxImageSide);
            pixels = processor.Process(source, size.Width, targetHeight: size.Height);
        }
        string stem = _model.Root + "embeddings.";
        string projection = stem + "patch_embeddings.projection";
        var patch = _model.Patch;
        if (pixels.size(2) < patch || pixels.size(3) < patch)
            throw new InvalidDataException("Detector image contains no complete patch.");
        var grid = nn.functional.conv2d(pixels, _weights[projection + ".weight"],
            _weights.Optional(projection + ".bias"), [patch, patch]);
        int h = checked((int)grid.size(2)), w = checked((int)grid.size(3));
        var extent = tensor(new[] { processor.OriginalWidth, processor.OriginalHeight, h, w });
        var state = cat([_weights[stem + "cls_token"], grid.flatten(2).transpose(1, 2),
            _weights[stem + "detection_tokens"]], 1);
        AddPositions(state, _weights[stem + "position_embeddings"], h, w);
        return (extent.MoveToOuterDisposeScope(), state.MoveToOuterDisposeScope());
    }

    private (Tensor Extent, Tensor State) Restore(PatchDetectionResize resize)
    {
        using var input = new ActivationStream(stage, false);
        long pixels = resize.PixelBound(stage.Limits.MaxImagePixels, stage.Limits.MaxImageSide);
        long limit = stage.Start > _model.Layers ? _model.Queries :
            checked(1L + _model.Queries + pixels / _model.Patch / _model.Patch);
        var frame = input.ReadBounded(ActivationLimit.Integers(4), ActivationLimit.Floats(3, limit, _model.Width));
        input.ExpectEnd();
        var extent = frame[0];
        if (extent.dtype != ScalarType.Int32 || extent.shape is not [4])
            throw new InvalidDataException("Missing detector image dimensions.");
        var size = resize.Resolve(extent[1].item<int>(), extent[0].item<int>(),
            stage.Limits.MaxImagePixels, stage.Limits.MaxImageSide);
        int h = size.Height / _model.Patch, w = size.Width / _model.Patch;
        int rows = stage.Start > _model.Layers ? _model.Queries : checked(1 + h * w + _model.Queries);
        if (h < 1 || w < 1 || extent[2].item<int>() != h || extent[3].item<int>() != w ||
            frame[1].dtype != ScalarType.Float32 ||
            !frame[1].shape.AsSpan().SequenceEqual([1L, rows, _model.Width]))
            throw new InvalidDataException("Incompatible detector activation.");
        return (extent, frame[1]);
    }

    private void AddPositions(Tensor state, Tensor positions, int height, int width)
    {
        if (!positions.shape.AsSpan().SequenceEqual([1L, _model.InitialTokens, _model.Width]))
            throw new InvalidDataException("Invalid patch positions.");
        if (height == _model.GridHeight && width == _model.GridWidth)
        {
            state.add_(positions);
            return;
        }
        using var scope = NewDisposeScope();
        state.select(1, 0).add_(positions.select(1, 0));
        state.narrow(1, state.size(1) - _model.Queries, _model.Queries)
            .add_(positions.narrow(1, positions.size(1) - _model.Queries, _model.Queries));
        var grid = positions.narrow(1, 1, _model.GridHeight * _model.GridWidth)
            .transpose(1, 2).reshape(1, _model.Width, _model.GridHeight, _model.GridWidth);
        var resized = nn.functional.interpolate(grid, [height, width], mode: InterpolationMode.Bicubic, align_corners: false);
        state.narrow(1, 1, height * width).add_(resized.flatten(2).transpose(1, 2));
    }
}
