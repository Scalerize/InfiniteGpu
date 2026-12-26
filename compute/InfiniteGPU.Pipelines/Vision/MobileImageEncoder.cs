using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record MobileImageConfiguration(MobileImageGeometry MobileImage, ImageSettings? ImageSettings = null,
    [property: JsonPropertyName("id2label")] Dictionary<int, string>? Labels = null);

internal sealed class MobileImageEncoder(StageContext stage, MobileImageConfiguration config)
{
    private readonly MobileImageGeometry _model = config.MobileImage;

    internal PipelineReply Run()
    {
        stage.Weights.UseFilters(PipelineFamily.Residual);
        _model.Validate();
        stage.OutputBlock(_model.Blocks, _model.PoolFirst || _model.Mask != null ? _model.Units.Length + 1 : _model.Blocks);
        if (_model.Width > stage.Limits.MaxImageSide ||
            _model.Height > stage.Limits.MaxImageSide || (long)_model.Width * _model.Height > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid mobile image stage.");
        var maps = new ImageFeatureBuffer(stage, channelsLast: false);
        bool dense = _model.Mask != null;
        if (stage.Task != "image-feature-extraction" && dense != (stage.Task == "image-segmentation"))
            throw new InvalidDataException("Incompatible mobile image output.");
        int height = 0, width = 0;
        Tensor x;
        if (stage.First)
        {
            using var scope = NewDisposeScope();
            using var section = Section("mobile.stem.");
            var processor = new ImageProcessor(stage, config.ImageSettings);
            var pixels = processor.Load(_model.Width, targetHeight: _model.Height);
            (height, width) = (processor.OriginalHeight, processor.OriginalWidth);
            maps.Validate(pixels, new(_model.Height, _model.Width, 3));
            var features = ImageConvolution.Apply(section ?? stage.Weights, pixels, "mobile.stem.conv", "mobile.stem.norm",
                2, padding: _model.Padding, epsilon: _model.Epsilon);
            x = Activate(features, _model.Activation).MoveToOuterDisposeScope();
            maps.Validate(x, _model.After(0));
        }
        else if (dense)
        {
            using var input = new ActivationStream(stage, false);
            var shape = _model.After(stage.Start - 1);
            var values = input.ReadBounded(ActivationLimit.Integers(2), ActivationLimit.Floats(4, shape.Rows, shape.Channels));
            input.ExpectEnd();
            if (values[0].shape is not [2]) throw new InvalidDataException("Missing image dimensions.");
            var size = MemoryMarshal.Cast<byte, int>(values[0].bytes);
            (height, width) = (size[0], size[1]);
            x = values[1];
            maps.Validate(x, shape);
        }
        else x = maps.Resume(_model.After(stage.Start - 1), []);
        if (dense && (height <= 0 || width <= 0 || (long)height * width > stage.Limits.SourcePixels))
            throw new InvalidDataException("Invalid semantic output dimensions.");

        for (int i = Math.Max(0, stage.Start - 1); i < _model.Units.Length && stage.Runs(i + 1); ++i)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            var unit = _model.Units[i];
            using var section = Section(unit.Prefix);
            var next = Branch(section ?? stage.Weights, x, unit);
            x.Dispose();
            x = next;
        }
        maps.Validate(x, _model.After(Math.Min(stage.End - 1, _model.Units.Length)));
        if (_model.Mask is { } mask)
        {
            if (!stage.Last)
            {
                using var output = new ActivationStream(stage, true);
                output.Write(tensor(new[] { height, width }), x);
                return new(Format: "igpa");
            }
            if (stage.Task == "image-feature-extraction") return Features(x);
            using var section = Section("mobile.mask.");
            using var logits = new ContextMask(stage, mask, section ?? stage.Weights).Logits(x);
            return SemanticMask.Render(stage, logits, height, width);
        }
        if (!stage.Last) return maps.Forward(x);
        if (stage.Task == "image-feature-extraction" && _model.PoolFirst) return Features(x);
        using var head = Section("mobile.head.");
        return Finish(head ?? stage.Weights, x);
    }

    private ModelWeights? Section(string path) => stage.MultiBlockStage ? stage.Weights.Section(path) : null;

    private Tensor Branch(ModelWeights weights, Tensor input, MobileUnit unit)
    {
        using var scope = NewDisposeScope();
        Tensor Conv(Tensor values, string name, string norm, int stride, int groups = 1) =>
            ImageConvolution.Apply(weights, values, unit.Prefix + name, unit.Prefix + norm,
                stride, dilation: unit.Dilation, groups: groups, padding: unit.Padding, epsilon: _model.Epsilon);
        bool inverted = unit.Projection == MobileProjection.Inverted;
        bool direct = unit.Projection == MobileProjection.Direct;
        bool fused = unit.Projection == MobileProjection.Fused;
        var source = inverted ? Activate(Conv(input, "conv_pw", "bn1", 1), unit.Activation) : input;
        string spatial = direct ? "conv" : fused ? "conv_exp" : "conv_dw";
        var projected = Conv(source, spatial, inverted ? "bn2" : "bn1", unit.Stride, direct || fused ? 1 : unit.Expanded);
        if (inverted) source.Dispose();
        var features = Activate(projected, unit.Activation);
        if (unit.Squeeze > 0) Gate(weights, features, unit);
        var output = direct ? features : Conv(features, inverted || fused ? "conv_pwl" : "conv_pw",
            inverted ? "bn3" : "bn2", 1);
        if (unit.Residual) output.add_(input);
        return output.MoveToOuterDisposeScope();
    }

    private void Gate(ModelWeights weights, Tensor x, MobileUnit unit)
    {
        using var scope = NewDisposeScope();
        var pooled = x.mean([2, 3], keepdim: true);
        var reduced = ImageConvolution.Apply(weights, pooled, unit.Prefix + "se.conv_reduce", null);
        var hidden = Activate(reduced, _model.HardGate ? MobileActivation.Relu : unit.Activation);
        var gate = ImageConvolution.Apply(weights, hidden, unit.Prefix + "se.conv_expand", null);
        x.mul_(_model.HardGate ? gate.add_(3).clamp_(0, 6).div_(6) : gate.sigmoid_());
    }

    private PipelineReply Finish(ModelWeights weights, Tensor x)
    {
        const string prefix = "mobile.head.";
        if (_model.PoolFirst) x = x.mean([2, 3], keepdim: true);
        var projection = ImageConvolution.Apply(weights, x, prefix + "conv", _model.PoolFirst ? null : prefix + "norm",
            epsilon: _model.Epsilon);
        x = Activate(projection, _model.Activation);
        if (stage.Task == "image-feature-extraction") return Features(x);
        var scores = weights.Linear(x.mean([2, 3]), prefix + "classifier").softmax(-1);
        return Classification.Top(Neural.Floats(scores), config.Labels);
    }

    private PipelineReply Features(Tensor x) =>
        FeatureMatrixOutput.Write(stage, x.flatten(2).transpose(1, 2));

    private static Tensor Activate(Tensor x, MobileActivation kind) => kind switch
    {
        MobileActivation.Silu => nn.functional.silu(x, inplace: true),
        MobileActivation.Relu => x.relu_(),
        MobileActivation.Relu6 => x.clamp_(0, 6),
        MobileActivation.HardSwish => x.mul_(x.add(3).clamp_(0, 6)).div_(6),
        _ => throw new InvalidDataException("Unsupported mobile activation.")
    };
}
