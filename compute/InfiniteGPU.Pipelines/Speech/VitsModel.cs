using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed partial class VitsModel(StageContext context, VitsConfiguration config)
{
    private readonly ModelWeights _weights = context.Weights;

    private IEnumerable<long[]> Windows()
    {
        var tokenizer = new VitsTokenizer(context.Model);
        var input = context.Parameters.Inputs["text"];
        if (context.Parameters.Passage == null)
            return tokenizer.Windows(context.Text("text"), context.Limits.SpeechWindowCharacters);
        if (input.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Missing passage windows.");
        return input.EnumerateArray().SelectMany(x =>
            tokenizer.Windows(x.GetString()!, context.Limits.SpeechWindowCharacters));
    }

    public PipelineReply Run()
    {
        _weights.UseFilters(PipelineFamily.Vits);
        using var source = context.First ? null : new ActivationStream(context, false);
        using var sink = context.Last ? null : new ActivationStream(context, true);
        using var pcm = context.Last ? new PcmOutput(context.OutputPath, config.SamplingRate, context.Limits) : null;
        using var tokens = context.First ? Windows().GetEnumerator() : null;
        var route = new VocoderIntervals(context, config);
        if (context.Last != context.Runs(checked(route.Duration + route.Bands.Length - 1)))
            throw new InvalidDataException("Invalid VITS stage.");
        while (tokens?.MoveNext() ?? !source!.End)
        {
            context.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            if (context.Start > route.Duration)
            {
                Process(route, route.Read(source!), sink, pcm);
                continue;
            }
            Tensor x;
            int seed;
            if (context.First)
            {
                var ids = tokens!.Current;
                seed = 17;
                foreach (long id in ids) seed = unchecked(seed * 31 + (int)id);
                x = _weights.Lookup("text_encoder.embed_tokens", ids).unsqueeze(0)
                    .mul_(Math.Sqrt(config.HiddenSize));
            }
            else
            {
                var frame = source!.ReadBounded(
                    ActivationLimit.Floats(3, 2L * context.Limits.SpeechWindowCharacters + 1, config.HiddenSize),
                    ActivationLimit.Integers());
                x = frame[0];
                if (x.shape is not [1, _, var width] || width != config.HiddenSize)
                    throw new InvalidDataException("Invalid VITS activation.");
                seed = frame[1].item<int>();
            }
            for (int i = 0; i < config.NumHiddenLayers; i++)
            {
                if (!context.Runs(i + 1)) continue;
                context.Cancellation.ThrowIfCancellationRequested();
                var next = Encode(x, i);
                x.Dispose();
                x = next;
            }
            if (!context.Runs(route.Duration))
            {
                sink!.Write(x, tensor(seed));
                continue;
            }
            manual_seed(seed & int.MaxValue);
            var (stats, durations, frames) = Predict(x.transpose(1, 2), route);
            var timeline = new VitsTimeline(stats, durations, frames, route.Bands[0].Margin, config.NoiseScale);
            while (!timeline.End)
            {
                using var tile = NewDisposeScope();
                context.Cancellation.ThrowIfCancellationRequested();
                Process(route, timeline.Next(context.Limits.SpeechFrameTile), sink, pcm);
            }
        }
        pcm?.Complete();
        return new(Format: context.Last ? "wav" : "igpa");
    }

    private void Process(VocoderIntervals route, WaveformTile input, ActivationStream? sink, PcmOutput? pcm)
    {
        int begin = Math.Max(1, context.Start - route.Duration);
        int end = Math.Min(route.Bands.Length, context.End - route.Duration);
        var tile = input;
        for (int i = begin; i < end; i++)
        {
            context.Cancellation.ThrowIfCancellationRequested();
            using var block = NewDisposeScope();
            var value = Transform(tile.Value, i);
            if (i == route.Bands.Length - 1) value = FinalProjection(value);
            var next = VocoderIntervals.Crop(tile, value,
                route.Bands[i].Scale / route.Bands[i - 1].Scale, route.Bands[i].Margin);
            tile.Value.Dispose();
            next.Value.MoveToOuterDisposeScope();
            tile = next;
        }
        if (sink != null) tile.Write(sink);
        else pcm!.Append(MemoryMarshal.Cast<byte, float>(tile.Value.contiguous().bytes));
    }

    internal Tensor Transform(Tensor input, int band)
    {
        int relative = band - config.PriorEncoderNumFlows - 1;
        if (relative < 0) return Coupling(input, -relative - 1);
        return relative == 0 ? ProjectInput(input) : Upsample(input, relative - 1);
    }

    private Tensor? Speaker(string path)
    {
        if (!_weights.Has("embed_speaker.weight")) return null;
        int index = context.Parameters.Inputs.TryGetValue("speaker", out var speaker) ? speaker.GetInt32() : 0;
        var vector = _weights["embed_speaker.weight"].narrow(0, index, 1).unsqueeze(-1);
        return Conv(vector, path);
    }

    private Tensor Kernel(string path) => _weights.Kernel(path);

    private long KernelWidth(string path) => _weights.Has(path + ".weight")
        ? _weights.KernelShape(path, 3)[2] : Kernel(path).size(2);

    private Tensor Conv(Tensor x, string path, long dilation = 1, long groups = 1)
    {
        long padding = checked((KernelWidth(path) - 1) * dilation / 2);
        if (_weights.Has(path + ".weight"))
            return _weights.Convolve(x, path, [1], [padding], [dilation], groups);
        return nn.functional.conv1d(x, Kernel(path), _weights.Optional(path + ".bias"),
            padding: padding, dilation: dilation, groups: groups);
    }
}
