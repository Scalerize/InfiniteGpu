using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

/// <summary>Test latent vectors and intermediate feature maps only. No PCM files or synthesis head.</summary>
internal static partial class VocoderPartitionChecks
{
    internal static void Verify(string? checkpoint)
    {
        if (checkpoint != null) Layout(checkpoint);
        set_num_threads(1);
        using var inference = inference_mode();
        long baseline = Tensor.TotalCount;
        var directory = Directory.CreateTempSubdirectory("InfiniteGPU-Vocoder-Bands-");
        try
        {
            using var scope = NewDisposeScope();
            Hidden(directory.FullName);
        }
        finally { directory.Delete(true); }
        if (Tensor.TotalCount != baseline) throw new InvalidDataException("Leaked vocoder tensors.");
    }

    private static void Hidden(string path)
    {
        var config = new VitsConfiguration
        {
            HiddenSize = 4, NumHiddenLayers = 1, PriorEncoderNumFlows = 2,
            PriorEncoderNumWavenetLayers = 2, FlowSize = 6, WavenetDilationRate = 2,
            UpsampleInitialChannel = 32, UpsampleRates = [2, 3, 2], UpsampleKernelSizes = [4, 5, 6],
            ResblockKernelSizes = [3, 5], ResblockDilationSizes = [[1, 2], [1, 3]]
        };
        var settings = config.Geometry();
        var bands = settings.Bands!;
        Boundaries(bands);
        manual_seed(875);
        Weights(path, config);
        using var weights = new ModelWeights(new SafeTensorArchive(path), CancellationToken.None);
        long[] durations = [3, 0, 7, 37, 4, 93];
        int rows = checked((int)durations.Sum());
        var stats = rand(1, config.FlowSize * 2, durations.Length);
        var limits = new PipelineRuntimeLimits { SpeechFrameTile = 7, MaxActivationMiB = 1 };
        var job = new PipelineJob("test/hidden", "", "feature-extraction", 0, [], [], 1, PipelineBundle.Runtime, limits);
        int start = config.NumHiddenLayers + 1;
        var stages = Enumerable.Range(0, bands.Length)
            .Select(i => new PipelineStage(i == 0 ? 0 : start + i, i == 0 ? start + 1 : 1, 0, 0)).ToArray();
        var context = new StageContext(path, path, weights, new(job, []), limits, CancellationToken.None);
        var model = new VitsModel(context, config);

        manual_seed(182);
        var reference = Timeline().Next(rows).Value;
        for (int i = 1; i < bands.Length; ++i) reference = model.Transform(reference, i);
        manual_seed(182);
        var timeline = Timeline();
        List<Tensor> hidden = [];
        long transferred = 0;
        for (int i = 0; i < stages.Length; i++)
        {
            var stage = context with { Parameters = new(job, [], new PipelinePartition(stages, i)) };
            var route = new VocoderIntervals(stage, config);
            using (var source = stage.First ? null : new ActivationStream(stage, false))
            using (var sink = stage.Last ? null : new ActivationStream(stage, true))
            {
                if (stage.First)
                {
                    Reject(() => new VocoderIntervals(stage, config).Reserve(16384));
                    route.Reserve(rows);
                }
                while (stage.First ? !timeline.End : !source!.End)
                {
                    using var frame = NewDisposeScope();
                    WaveformTile output;
                    if (stage.First) output = timeline.Next(limits.SpeechFrameTile);
                    else
                    {
                        var input = route.Read(source!);
                        var value = model.Transform(input.Value, i);
                        output = VocoderIntervals.Crop(input, value, bands[i].Scale / bands[i - 1].Scale, bands[i].Margin);
                    }
                    if (sink != null) output.Write(sink);
                    else hidden.Add(output.Value.MoveToOuterDisposeScope());
                }
            }
            if (stage.Last) continue;
            long actual = new FileInfo(stage.OutputPath).Length;
            if (actual != 9 + bands[i].TransferBytes(rows, limits.SpeechFrameTile))
                throw new InvalidDataException("Vocoder transfer mismatched.");
            transferred += actual;
            File.Move(stage.OutputPath, stage.InputPath, true);
        }
        var joined = cat(hidden.ToArray(), 2);
        double maximum = (reference - joined).abs().max().item<float>();
        if (!double.IsFinite(maximum) || maximum > 1e-5 || reference.abs().max().item<float>() == 0)
            throw new InvalidDataException($"Hidden states diverged by {maximum:G5}.");
        Console.WriteLine($"PASS {bands.Length} bands, {rows} input rows, {transferred} IGPA bytes, max={maximum:G5}.");

        VitsTimeline Timeline() => new(stats, durations, rows, bands[0].Margin, .125f);
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("A predicted transfer above MaxActivationMiB was accepted.");
    }
}
