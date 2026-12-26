using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Vision;

internal sealed record RecurrentVideoConfiguration(RecurrentVideoGeometry RecurrentVideo,
    [property: JsonPropertyName("id2label")] Dictionary<int, string>? Labels);

/// <summary>Each visual block consumes an independent frame interval. Only the recurrent blocks
/// see a complete sequence. Repeated samples share the same visual features until that boundary.</summary>
internal sealed class RecurrentVideoModel(StageContext stage, RecurrentVideoConfiguration config)
{
    private readonly RecurrentVideoGeometry _model = config.RecurrentVideo;
    private readonly ResidualBlocks _visual = new(stage, "", "relu", true);

    internal PipelineReply Run()
    {
        stage.Weights.UseFilters(PipelineFamily.Residual, recurrentStem: _model.Stem);
        _model.Validate();
        if (stage.Start < 0 || stage.Start >= _model.Blocks || stage.End <= stage.Start ||
            stage.Last != (stage.End >= _model.Blocks) || _model.NumFrames > stage.Limits.MaxVideoFrames ||
            _model.ImageSize > stage.Limits.MaxImageSide || (long)_model.ImageSize * _model.ImageSize > stage.Limits.MaxImagePixels)
            throw new InvalidDataException("Invalid recurrent video stage or video exceeds server policy.");
        using var scope = NewDisposeScope();
        stage.Cancellation.ThrowIfCancellationRequested();
        using var output = stage.Last ? null : new ActivationStream(stage, true);
        if (stage.End <= _model.FirstRecurrent)
        {
            Frames(null, output);
            return new(Format: "igpa");
        }

        Tensor sequence;
        if (stage.Start > _model.FirstRecurrent)
        {
            using var input = new ActivationStream(stage, false);
            int width = _model.Recurrent[stage.Start - _model.FirstRecurrent].InputWidth;
            sequence = input.ReadBounded(ActivationLimit.Floats(2, _model.NumFrames, width))[0];
            Check(sequence, _model.NumFrames, width);
            input.ExpectEnd();
        }
        else
        {
            sequence = empty([_model.NumFrames, _model.Backbone[^1].OutputWidth], ScalarType.Float32);
            Frames(sequence, null);
        }

        var temporal = new RecurrentVideoTemporal(stage, _model);
        for (int i = 0; i < _model.Recurrent.Length; ++i)
        {
            if (!stage.Runs(_model.FirstRecurrent + i)) continue;
            var next = temporal.Layer(sequence, i);
            sequence.Dispose();
            sequence = next;
        }
        if (output is null) return temporal.Head(sequence, config.Labels);
        output.Write(sequence);
        return new(Format: "igpa");
    }

    private void Frames(Tensor? sequence, ActivationStream? output)
    {
        var limit = ActivationLimit.Floats(2, 1, _model.Backbone[^1].OutputWidth);
        if (!stage.First && stage.Start < _model.FirstRecurrent)
        {
            var input = _model.Backbone[stage.Start - 1];
            limit = ActivationLimit.Floats(4, (long)input.InputSide * input.InputSide, input.InputWidth);
        }
        VideoInput.VisitIntervals(stage, _model.NumFrames, _model.ImageSize, _model.Sampling, sequence is not null, limit, Process);

        void Process(Tensor image, int first, int count)
        {
            if (stage.First) Check(image, 1, 3, _model.ImageSize, _model.ImageSize);
            else if (stage.Start == _model.FirstRecurrent) Check(image, 1, _model.Backbone[^1].OutputWidth);
            else
            {
                var layer = _model.Backbone[stage.Start - 1];
                Check(image, 1, layer.InputWidth, layer.InputSide, layer.InputSide);
            }

            var x = stage.First ? _visual.Stem(image, _model.Stem, _model.StemNorm) : image;
            for (int block = Math.Max(1, stage.Start); block < Math.Min(stage.End, _model.FirstRecurrent); ++block)
                x = _visual.Block(x, _model.Backbone[block - 1]);
            if (stage.Runs(_model.FirstRecurrent - 1)) x = x.mean([2, 3]);
            if (sequence is not null) sequence.narrow(0, first, count).copy_(x);
            else output!.Write(x, tensor(new[] { first, count }));
        }
    }

    private static void Check(Tensor value, params ReadOnlySpan<long> shape)
    {
        if (value.dtype != ScalarType.Float32 || !value.shape.AsSpan().SequenceEqual(shape))
            throw new InvalidDataException("Invalid recurrent video feature shape.");
    }
}
