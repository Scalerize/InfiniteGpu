using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record CodecConfiguration(CodecEncoderGeometry WaveformCodec);

/// <summary>Continuous features before quantization. No quantizer or decoder weights are used.</summary>
internal sealed class CodecEncoder(StageContext stage, CodecEncoderGeometry shape)
{
    private readonly CodecConvolutions _convolutions = new(stage.Weights, shape);

    internal PipelineReply Run()
    {
        if (stage.Last != stage.Runs(shape.Steps.Length - 1) ||
            !shape.Parallel && stage.Parameters.Partition is { MaxWindows: > 1 })
            throw new InvalidDataException("Invalid codec stage.");
        var memory = shape.Steps.Where((step, i) => step.Operation == CodecOperation.Memory && stage.Runs(i))
            .ToDictionary(step => step.RecurrentIndex, step => new CodecMemory(step));
        var last = shape.Steps[^1];
        var history = shape.Continuous && stage.Last && last.Kernel > 1 ? empty(1, last.Input, last.Kernel - 1) : null;
        int offset = 0, tile = shape.Tile(stage.Limits.SpeechFrameTile);
        using var tracks = stage.First
            ? WaveformSource.Open(stage, shape.SampleRate, shape.InputWindow(tile), channels: shape.Channels) : null;
        using var source = stage.First ? null : new ActivationStream(stage, false);
        using var sink = stage.Last ? null : new ActivationStream(stage, true);
        using var results = FeatureMatrixOutput.Open(stage, shape.Width);
        bool initial = true;
        while (tracks != null ? offset < tracks.Length : !source!.End)
        {
            using var scope = NewDisposeScope();
            stage.Cancellation.ThrowIfCancellationRequested();
            var (x, first, count, residual) = tracks != null
                ? CodecWindow.Read(tracks, shape, tile, ref offset)
                : CodecWindow.Read(source!, shape, stage.Start, tile);
            for (int i = stage.Start; i < Math.Min(stage.End, shape.Steps.Length); ++i)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                var step = shape.Steps[i];
                var previous = x;
                if (step.Operation == CodecOperation.Memory)
                {
                    if (step.RecurrentIndex == 0)
                    {
                        if (shape.Continuous)
                        {
                            x = x.narrow(2, first, count);
                            first = 0;
                        }
                        residual = x;
                    }
                    x = memory[step.RecurrentIndex].Transform(stage, x, !shape.Continuous);
                    if (!shape.Carry(i))
                    {
                        x.add_(residual!);
                        residual!.Dispose();
                        residual = null;
                    }
                }
                else if (step.Operation == CodecOperation.Output && history is not null)
                    x = CausalTail(step, x, history, initial);
                else
                    x = _convolutions.Transform(step, x);
                if (!ReferenceEquals(previous, residual)) previous.Dispose();
            }
            if (sink != null) new WaveformTile(x, first, count, residual).Write(sink);
            else results!.Add(x.narrow(2, first, count).transpose(1, 2));
            initial = false;
        }
        return results?.Complete() ?? new(Format: "igpa");
    }

    private Tensor CausalTail(CodecLayer step, Tensor x, Tensor history, bool initial)
    {
        using var scope = NewDisposeScope();
        int overlap = step.Kernel - 1;
        if (!initial) x = cat([history, x], 2);
        if (x.size(2) >= overlap) history.copy_(x.narrow(2, x.size(2) - overlap, overlap));
        var y = _convolutions.Transform(step, x);
        if (!initial) y = y.narrow(2, overlap, y.size(2) - overlap);
        return y.MoveToOuterDisposeScope();
    }
}
