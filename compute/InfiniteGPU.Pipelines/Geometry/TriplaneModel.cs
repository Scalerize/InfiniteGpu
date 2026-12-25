using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Diffusion;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using TorchSharp;
using static TorchSharp.torch;
using static InfiniteGPU.Compute.Models.TriplaneConfiguration;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Pass the image context, learned residual and evolving planes across arbitrary layer cuts.
/// The context drops out after the final cross-attention. Only upsampled planes reach the field.</summary>
internal sealed class TriplaneModel(StageContext stage, TriplaneConfiguration model)
{
    internal sealed record Config(TriplaneConfiguration TriplaneField);

    private Tensor? _image, _residual, _tokens, _features;

    public PipelineReply Run()
    {
        model.Validate();
        int end = stage.End == int.MaxValue ? model.Blocks : stage.End;
        if (stage.Start < 0 || stage.Start >= end || end > model.Blocks || stage.Last != (end == model.Blocks) ||
            model.ImageSize > stage.Limits.MaxImageSide || (long)model.ImageSize * model.ImageSize > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid plane generation stage or image dimensions.");
        int side = model.MeshSide(stage.Limits.MeshResolution);
        int tile = stage.Limits.PrefillChunkTokens;
        if (tile <= 0) throw new InvalidDataException("Invalid projection tile.");
        using var scope = NewDisposeScope();
        if (!stage.First) Restore();
        if (stage.Start < model.Projection) EncodeImage();
        var blocks = new DiffusionBlocks(stage.Weights, model.Planes.Groups, 1e-6, 1, stage.Cancellation);
        if (stage.Runs(model.Projection)) Initialize(blocks);
        for (int i = 0; i < model.Planes.Layers; ++i)
        {
            if (!stage.Runs(model.Projection + 1 + i)) continue;
            stage.Cancellation.ThrowIfCancellationRequested();
            var next = blocks.Transformer(_tokens!, _image!, Stack + i, model.Planes.Heads, tile);
            _tokens!.Dispose();
            _tokens = next;
            if (i + 1 == model.Planes.Layers)
            {
                _image!.Dispose();
                _image = null;
            }
        }
        if (stage.Runs(model.Upsample)) UpsamplePlanes();
        if (!stage.Last) return Forward(end);
        var field = new TriplaneField(stage.Weights, model.Field, _features!, side, FieldTile(tile, side), stage.Cancellation);
        using var writer = new SurfacePly(stage, field, model.Field.Radius);
        new SurfaceExtractor(side, model.Field.Threshold, field.Slice, writer, stage.Cancellation).Extract();
        return writer.Complete();
    }

    private void EncodeImage()
    {
        var config = model.Image;
        var vision = new VisionTransformer(stage, new VisionConfiguration
        {
            ModelType = "vit", ImageSize = config.Size, HiddenSize = config.Width, PatchSize = config.Patch,
            NumHiddenLayers = config.Layers, NumAttentionHeads = config.Heads, LayerNormEps = config.Epsilon
        }, Encoder);
        if (stage.First)
        {
            Tensor pixels;
            using (var stream = File.OpenRead(Path.Combine(stage.Directory, "input.image")))
            using (var image = new ImageProcessor(stage).Decode(stream))
                pixels = SpatialImageInput.Rgb(image, model.ImageSize, stage.Cancellation);
            using (pixels) _image = vision.Embed(pixels, interpolation: InterpolationMode.Bicubic);
        }
        for (int i = 0; i < config.Layers; ++i)
        {
            if (!stage.Runs(i + 1)) continue;
            stage.Cancellation.ThrowIfCancellationRequested();
            var next = vision.Block(_image!, i);
            _image!.Dispose();
            _image = next;
        }
        if (!stage.Runs(config.Layers)) return;
        var context = stage.Weights.Norm(_image!, Encoder + "layernorm", config.Epsilon);
        _image!.Dispose();
        _image = context;
    }

    private void Initialize(DiffusionBlocks blocks)
    {
        using var scope = NewDisposeScope();
        var x = stage.Weights[Queries].permute(1, 0, 2, 3).reshape(1, model.Planes.Width, -1);
        _residual = x.transpose(1, 2).contiguous().MoveToOuterDisposeScope();
        var norm = blocks.Group(x, "backbone.norm");
        _tokens = stage.Weights.Linear(norm.transpose(1, 2), "backbone.proj_in").MoveToOuterDisposeScope();
    }

    private void UpsamplePlanes()
    {
        using var scope = NewDisposeScope();
        var planes = model.Planes;
        var x = stage.Weights.Linear(_tokens!, "backbone.proj_out").add_(_residual!);
        _tokens!.Dispose();
        _residual!.Dispose();
        var source = x.reshape(3, planes.Side, planes.Side, planes.Width).permute(0, 3, 1, 2);
        _features = nn.functional.conv_transpose2d(source, stage.Weights[Upsampler + ".weight"],
            stage.Weights[Upsampler + ".bias"], [planes.Upscale, planes.Upscale]).MoveToOuterDisposeScope();
    }

    private void Restore()
    {
        if (new FileInfo(stage.InputPath).Length != model.TransferBytes(stage.Start - 1))
            throw new InvalidDataException("Mismatched plane activation length.");
        using var input = new ActivationStream(stage, false);
        var planes = model.Planes;
        if (stage.Start == model.Blocks - 1)
            _features = Require(input.Read(1)[0], [3, planes.Channels, planes.OutputSide, planes.OutputSide]);
        else if (stage.Start <= model.Projection)
            _image = Require(input.Read(1)[0], [1, model.Image.Tokens, model.Image.Width]);
        else
        {
            var frame = input.Read(stage.Start == model.Upsample ? 2 : 3);
            _tokens = Require(frame[0], [1, planes.Tokens, planes.Inner]);
            _residual = Require(frame[1], [1, planes.Tokens, planes.Width]);
            if (frame.Length == 3) _image = Require(frame[2], [1, model.Image.Tokens, model.Image.Width]);
        }
        input.ExpectEnd();

        static Tensor Require(Tensor value, ReadOnlySpan<long> shape) =>
            value.dtype == ScalarType.Float32 && value.shape.AsSpan().SequenceEqual(shape) ? value :
                throw new InvalidDataException("Mismatched plane activation dimensions.");
    }

    private PipelineReply Forward(int end)
    {
        if (model.TransferBytes(end - 1) > (long)stage.Limits.MaxActivationMiB << 20)
            throw new InvalidDataException("Plane features exceed TaskLimits:Pipelines:MaxActivationMiB.");
        using var output = new ActivationStream(stage, true);
        if (end == model.Blocks - 1) output.Write(_features!);
        else if (end <= model.Projection) output.Write(_image!);
        else if (end == model.Upsample) output.Write(_tokens!, _residual!);
        else output.Write(_tokens!, _residual!, _image!);
        return new(Format: "igpa");
    }
}
