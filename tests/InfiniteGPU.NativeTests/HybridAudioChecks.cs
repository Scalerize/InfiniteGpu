using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

/// <summary>Compare tiled and direct acoustic encoding on an already staged subset of a hybrid checkpoint.</summary>
internal static class HybridAudioChecks
{
    internal static void Run(string[] args)
    {
        if (args.Length == 0)
        {
            AudioChecks.VerifyBudget();
            VerifyWorkspace();
            return;
        }
        if (args is not [var model, var audio, ..])
            throw new ArgumentException("Expected checkpoint wave [layers threads export streamFromBytes].");
        using var description = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(model, "config.json")));
        var encoder = description.RootElement.GetProperty("audio_encoder_config");
        var shape = HybridGeometry.Read(encoder.GetProperty("text_config"), encoder.GetProperty("sliding_window").GetInt32());
        int layers = args.Length > 2 ? int.Parse(args[2]) : shape.Layers;
        int threads = args.Length > 3 ? int.Parse(args[3]) : 1;
        set_num_threads(threads);
        using var inference = inference_mode();
        using var scope = NewDisposeScope();
        using var weights = new ModelWeights(new SafeTensorArchive(model), CancellationToken.None);
        var filter = HybridAudioEncoder.ReadFilter(model);
        var limits = new PipelineRuntimeLimits();
        var samples = WaveReference.Decode(File.ReadAllBytes(audio), filter.SamplingRate, limits, CancellationToken.None);
        int frames = filter.Frames(samples.Length), count = (frames - 1) / filter.EncoderStride + 1;
        var job = new PipelineJob("test/checkpoint", "", "audio-feature-extraction", 0, [], [], 32, PipelineBundle.Runtime, limits);
        HybridAudioEncoder Stage(int frameTile, int prefill)
        {
            var options = limits with { SpeechFrameTile = frameTile, PrefillChunkTokens = prefill };
            var stage = new StageContext(model, model, weights, new(job, []), options, CancellationToken.None);
            return new(stage, shape);
        }
        var whole = Stage(checked(count * filter.EncoderStride), count);
        var tiled = Stage(Math.Max(1, frames / 4), Math.Max(1, count / 5));
        long start = Stopwatch.GetTimestamp();
        var first = whole.Embed(samples);
        double initial = Stopwatch.GetElapsedTime(start).TotalSeconds;
        if (first.shape is not [var n, var d] || n != count || d != shape.Width)
            throw new InvalidDataException("Incorrect frame count after acoustic embedding.");
        var blocks = tiled.Embed(samples);
        Equal("spectrogram and downsampling", first, blocks);
        if (layers > 0)
        {
            start = Stopwatch.GetTimestamp();
            var direct = whole.Transform(first, new(0, layers));
            double normal = Stopwatch.GetElapsedTime(start).TotalSeconds;
            start = Stopwatch.GetTimestamp();
            int split = Math.Max(1, layers / 2);
            var partial = tiled.Transform(blocks, new(0, split));
            if (layers > split) partial = tiled.Transform(partial, new(split, layers - split));
            double partitioned = Stopwatch.GetElapsedTime(start).TotalSeconds;
            Equal("encoder", direct, partial);
            Console.WriteLine($"Direct {normal:F3}s, split {partitioned:F3}s");
            if (layers == shape.Layers)
            {
                var projected = whole.Project(direct);
                Equal("audio projection", projected, tiled.Project(partial));
                if (projected.size(1) != description.RootElement.GetProperty("text_config").GetProperty("hidden_size").GetInt32())
                    throw new InvalidDataException("Audio and text dimensions differ.");
                if (args.Length > 4)
                {
                    weights.ReleaseBuffers();
                    var tower = HybridModel.Read(description.RootElement);
                    long streamFrom = args.Length > 5 ? long.Parse(args[5]) : 0;
                    CheckBridge(model, audio, args[4], tower, threads, projected, weights, streamFrom);
                }
            }
        }
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"PASS {samples.Length / (double)filter.SamplingRate:F3}s, stem {initial:F3}s, " +
            $"{frames} frames, {count} tokens, {layers} layers, peak {process.PeakWorkingSet64 >> 20}MiB.");
    }

    private static void VerifyWorkspace()
    {
        var shape = new HybridGeometry(32, 48, 4, 2, 8, 128000, "f", 7, 4, 1e-5,
            10000, 10000, 1, 1, false, false, false, false, 1);
        HybridModel Build(string operators) => new(new(shape with { Operators = operators }, "", "lm_head.weight", 32, ""),
            "", null, null, null, null, 31, null, shape, null, null, null, 128, 16);
        long Feedback(string operators)
        {
            var path = Build(operators).ForTask("text-generation", 7);
            return path.Workspace(8, 7, 16, 1, 1, 1, 86400, 384, 1, 0).Peak[path.Bridge];
        }
        // The extra layers add only their own persistent histories. The operator workspace is reused.
        foreach (char op in "csf")
        {
            long delta = Feedback(new string(op, 3)) - Feedback(op.ToString());
            var layer = shape with { Operators = op.ToString() };
            if (delta != 2 * sizeof(float) * layer.CacheElements(0, 8 + 1 + 128 + 7))
                throw new InvalidDataException("A feedback stage did not budget every layer's history.");
        }
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-AudioFilter-");
        try
        {
            var settings = new { sampling_rate = 22050, hop_length = 220, n_fft = 512 };
            void Check(object value, bool standalone)
            {
                string file = standalone ? HybridAudioFilter.Standalone : HybridAudioFilter.Processor;
                File.WriteAllBytes(Path.Combine(temp.FullName, file), JsonSerializer.SerializeToUtf8Bytes(value));
                var server = Build("f").WithProcessor(JsonSerializer.SerializeToElement(value), standalone);
                var worker = HybridAudioEncoder.ReadFilter(temp.FullName);
                if (server.SampleRate != worker.SamplingRate || server.Fourier != worker.Fourier ||
                    server.Hop != worker.HopLength || server.Stride != worker.EncoderStride)
                    throw new InvalidDataException("Server and worker selected different front ends.");
                var path = server.ForTask("automatic-speech-recognition", 2);
                long Peak(int seconds) => path.Workspace(0, 2, 256, 1, 1, 1, seconds, 384, 1, 108844).Peak[0];
                if (Peak(30) != Peak(86400))
                    throw new InvalidDataException("A short WAV was budgeted for the entire allowed duration.");
            }
            Check(settings, true);
            Check(new { feature_extractor = new { sampling_rate = 24000, hop_length = 240 } }, false);
            Check(new { }, false);
        }
        finally { temp.Delete(true); }
        Console.WriteLine("PASS hybrid processor priority, waveform bounds and per-layer feedback histories.");
    }

    // End the fixture at the text bridge. Its prompt, embeddings and decoder can live on another machine.
    private static void CheckBridge(string model, string audio, string export, HybridModel tower, int threads,
        Tensor reference, ModelWeights weights, long streamFrom)
    {
        if (File.Exists(export) || Directory.Exists(export)) throw new ArgumentException("Expected a new fixture folder.");
        const string task = "automatic-speech-recognition";
        var archive = new SafeTensorArchive(model);
        var path = tower.ForTask(task, 2);
        var network = path.Network();
        var budget = path.Workspace(0, 2, 256, 1, 1, 1, 86400, 384, 1, new FileInfo(audio).Length);
        Console.WriteLine($"Server workspace stem {budget.Peak[0]}B, max acoustic layer {budget.Peak[1..path.Bridge].Max()}B, " +
            $"generation {budget.Peak[path.Bridge]}B.");
        int[] cuts = [0, 1, 1 + tower.Audio!.Layers / 2, path.Bridge - 1, path.Bridge, path.Blocks];
        var boundaries = cuts.Distinct().Order().ToArray();
        var plan = new PipelineStage[boundaries.Length - 1];
        for (int i = 0; i < plan.Length; ++i)
        {
            var range = new LayerRange(boundaries[i], boundaries[i + 1] - boundaries[i]);
            long bytes = archive.Tensors.Where(t => network.Includes(t.Name, range)).Sum(t => t.Length);
            plan[i] = new(range.Start, range.Count, 0, bytes) { StreamFromBytes = streamFrom };
        }
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = 8, SpeechFrameTile = 80 };
        var job = new PipelineJob("test/checkpoint", RepositoryFixture.Revision, task, archive.Tensors.Sum(t => t.Length),
            [], [], 2, PipelineBundle.Runtime, limits);
        var seen = new HashSet<string>();
        string previous = "";
        for (int i = 0; i < plan.Length - 1; ++i)
        {
            var source = Directory.CreateDirectory(Path.Combine(export, $"weights-stage-{i}")).FullName;
            var work = Directory.CreateDirectory(Path.Combine(export, $"stage-{i}-0")).FullName;
            var range = new LayerRange(plan[i].First, plan[i].Count);
            LocalCheckpoint.Materialize(archive, network, range, model, source);
            var assigned = new SafeTensorArchive(source);
            if (assigned.Tensors.Any(t => !seen.Add(t.Name)) || assigned.Tensors.Sum(t => t.Length) != plan[i].DownloadBytes)
                throw new InvalidDataException("Wrong acoustic bridge tensor assignment.");
            if (i == 0) File.Copy(audio, Path.Combine(work, "input.audio"));
            else File.Move(previous, Path.Combine(work, "input.activation"));
            var parameters = new PipelineParameters(job, [], new(plan, i));
            var reply = PipelineRunner.RunModel(work, source, parameters, limits, threads, default);
            if (!reply.Ok || reply.Format != "igpa") throw new InvalidDataException("Bridge stage returned no activation.");
            OfflineStageReference.Save(work, new(threads, parameters), reply);
            previous = Path.Combine(work, "result.bin");
            Console.WriteLine($"Bridge [{range.Start},{range.End}) {assigned.Tensors.Count} tensors, {plan[i].DownloadBytes}B " +
                $"in {reply.Seconds:F3}s, {new FileInfo(previous).Length}B of activations.");
        }
        var sink = Directory.CreateDirectory(Path.Combine(export, "bridge")).FullName;
        var incoming = new PipelineParameters(job, [], new(plan, plan.Length - 1));
        var context = new StageContext(sink, model, weights, incoming, limits, default);
        File.Move(previous, context.InputPath);
        using var stream = new ActivationStream(context, false);
        var output = stream.Read(1)[0];
        stream.ExpectEnd();
        if (seen.Count != archive.Tensors.Count(t => network.Includes(t.Name, new(0, path.Bridge))) ||
            !output.shape.AsSpan().SequenceEqual(reference.shape))
            throw new InvalidDataException("Incorrect projected features at the text bridge.");
        Equal("bridge", reference, output);
    }

    private static void Equal(string operation, Tensor baseline, Tensor tiled)
    {
        using var scope = NewDisposeScope();
        var error = baseline - tiled;
        double rms = baseline.square().mean().sqrt().item<float>();
        double relative = error.square().mean().sqrt().item<float>() / rms;
        double max = error.abs().max().item<float>();
        Console.WriteLine($"{operation} rms={rms:E3}, relative error={relative:E3}, peak error={max:E3}");
        if (!double.IsFinite(relative) || relative > 1e-4)
            throw new InvalidDataException("Hybrid acoustic partitions differ from the full model.");
    }
}
