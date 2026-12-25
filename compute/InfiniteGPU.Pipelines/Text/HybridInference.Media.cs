using System.Runtime.InteropServices;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

internal sealed partial class HybridInference
{
    private void EncodeVision(MediaSequence media)
    {
        int merge = Model.Folded?.Merge ?? Model.Vision!.Merge;
        IVisionGridEncoder encoder = Model.Folded is { } folded ? new FoldedPatchEncoder(stage, folded)
            : new HybridVisionEncoder(stage, Model.Vision!, Model.Prefix);
        media.EncodeVision(stage, encoder, path.Bridge, merge, path.Video, Model.Folded != null);
    }

    private void EncodeAudio(MediaSequence media)
    {
        var audio = Model.Audio!;
        var encoder = new HybridAudioEncoder(stage, audio, Model.Prefix);
        using var scope = NewDisposeScope();
        var hidden = stage.First ? encoder.Embed() : Read();
        if (stage.Start != path.Bridge) Check(hidden, audio.Width, audio.Positions);
        int start = Math.Max(0, stage.Start - 1), end = Math.Min(audio.Layers, stage.End - 1);
        if (start < end) hidden = encoder.Transform(hidden, new(start, end - start));
        if (stage.Runs(path.Bridge - 1)) hidden = encoder.Project(hidden);
        if (stage.End <= path.Bridge)
        {
            using var sink = new ActivationStream(stage, true);
            sink.Write(hidden);
        }
        else media.Add(hidden, 0, 1, -1);
    }

    private int FrameLimit()
    {
        var codec = Model.Codec!;
        long samples = Math.Min(((long)stage.Limits.MaxOutputMiB << 20) / 2 - 22,
            (long)stage.Limits.MaxAudioOutputSeconds * codec.SampleRate);
        return (int)Math.Min(Math.Min(samples / codec.FrameSamples, Limit), codec.Decoder.Positions / codec.FrameStack);
    }

    private PipelineReply DecodeSpeech(Tensor input)
    {
        var model = Model.Codec!;
        var codec = new HybridAudioCodec(stage, model);
        int start = path.Projection + 1;
        var hidden = input;
        if (stage.Runs(start))
        {
            if (input.size(0) > FrameLimit()) throw new InvalidDataException("Too many speech frames.");
            hidden = codec.Embed(input);
        }
        Check(hidden, model.Decoder.Width, checked(FrameLimit() * model.FrameStack));
        if (hidden.size(0) % model.FrameStack != 0) throw new InvalidDataException("Misaligned speech frames.");
        int a = Math.Max(0, stage.Start - start - 1);
        int b = Math.Min(model.Decoder.Layers, stage.End - start - 1);
        if (a < b) hidden = codec.Transform(hidden, new(a, b - a));
        if (!stage.Last) return Send(hidden);
        using var samples = codec.Project(hidden);
        using var pcm = new PcmOutput(stage.OutputPath, model.SampleRate, stage.Limits);
        pcm.Append(MemoryMarshal.Cast<byte, float>(samples.contiguous().bytes));
        pcm.Complete();
        return new(Format: "wav", OutputUnits: checked((int)(hidden.size(0) / model.FrameStack)));
    }
}
