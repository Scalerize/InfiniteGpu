using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

/// <summary>Compare continuous features before quantization. No sound generation or audio decoder.</summary>
internal static class CodecChecks
{
    private const string TaskName = "audio-feature-extraction";

    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var source, var wave, var headers, .. var options] || options.Length > 1)
            throw new ArgumentException("Expected encoder weights, WAV, original header and optional export directory.");
        string? export = options.SingleOrDefault();
        if (export != null && (File.Exists(export) || Directory.Exists(export)))
            throw new ArgumentException("Use a new fixture directory.");
        set_num_threads(1);
        using var hub = new HubClient(new RepositoryFixture(source));
        var catalog = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct), new(), ct);
        var bundle = catalog.ForTask(TaskName, 1);
        var model = bundle.Network!;
        var shape = model.CodecEncoder ?? throw new InvalidDataException("A verified waveform encoder is required.");
        var keys = ValidateHeader(source, headers, shape, catalog.Index!);
        if (wave == "-")
        {
            Console.WriteLine($"PASS header only, {shape.Steps.Length} blocks, {keys.Count} encoder tensors.");
            return;
        }
        var limits = new PipelineRuntimeLimits();
        byte[] file = File.ReadAllBytes(wave);
        int samples = WaveReference.Decode(file, shape.SampleRate, limits, ct).Length;
        int rows = shape.Frames(samples);
        Console.WriteLine($"{shape.SampleRate} Hz {shape.Channels}ch {samples} samples -> {rows}x{shape.Width} " +
            $"hop={shape.Hop} margin={shape.History}/{shape.Future} chunk={shape.Chunk}/{shape.ChunkStride}");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Codecs-");
        try
        {
            const int tile = 23;
            int n = model.Blocks;
            int[] cuts = shape.MemoryLayers > 0
                ? [0, n / 2, n - 1 - shape.MemoryLayers, n - 2, n - 1, n]
                : [0, n / 3, 2 * n / 3, n - 2, n];
            var reference = await Run("reference", [0, n], rows);
            var tiled = await Run("tiled", [0, n], tile);
            Compare(reference, tiled, false);
            var partitioned = await Run("split", cuts.Distinct().Order().ToArray(), tile, export);
            Compare(tiled, partitioned, true);
            Console.WriteLine($"PASS {n} blocks, {keys.Count} encoder tensors, {catalog.Index!.Sum(t => t.Length)} B.");

            async Task<float[]> Run(string label, int[] boundaries, int size, string? capture = null)
            {
                string root = capture ?? Path.Combine(temp.FullName, label);
                int parallel = boundaries.Length > 3 && model.IndependentWindows(TaskName) ? 2 : 1;
                var policy = limits with { SpeechFrameTile = size };
                var input = WaveformBudget.Estimate(file.Length, shape.SampleRate, policy.MaxAudioInputSeconds,
                    policy.MinSampleRateHz, policy.MaxSampleRateHz, windowSamples: shape.InputWindow(size));
                var budget = shape.Budget(samples, size, checked(input.BufferBytes * shape.Channels), parallel);
                var job = new PipelineJob(bundle.Repository, bundle.Revision, TaskName, 0, [], [], 1, PipelineBundle.Runtime, policy);
                var ranges = boundaries.Zip(boundaries.Skip(1), (a, b) => new LayerRange(a, b - a)).ToArray();
                var stages = ranges.Select(s => new PipelineStage(s.Start, s.Count,
                    budget.Peaks[s.Start..s.End].Max() + bundle.Layout!.Blocks[s.Start..s.End].Sum(x => x.Resident),
                    bundle.Layout!.Blocks[s.Start..s.End].Sum(x => x.Transfer))).ToArray();
                var chain = new OfflineStageChain(job, [], stages, parallel, 1, capture != null,
                    name => Directory.CreateDirectory(Path.Combine(root, name)).FullName,
                    work => File.Copy(wave, Path.Combine(work, "input.audio")));
                HashSet<string> seen = [];
                PipelineReply? result = null;
                for (int i = 0; i < ranges.Length; i++)
                {
                    var path = Directory.CreateDirectory(Path.Combine(root, $"weights-stage-{i}")).FullName;
                    await hub.MaterializeAsync(bundle, ranges[i], new(), path, ct);
                    var archive = new SafeTensorArchive(path);
                    if (archive.Tensors.Any(t => !model.Includes(t.Name, ranges[i]) || !seen.Add(t.Name)) ||
                        File.Exists(Path.Combine(path, "preprocessor_config.json")))
                        throw new InvalidDataException("Unnecessary weights or metadata reached the worker.");
                    long before = chain.ActivationBytes;
                    result = chain.Run(i, path, ranges.Length > 1, ct);
                    long bytes = chain.ActivationBytes - before;
                    long bound = budget.Transfers[ranges[i].End - 1];
                    if (bytes > bound) throw new InvalidDataException($"Codec transfer {bytes} exceeds {bound}.");
                }
                if (!keys.SetEquals(seen)) throw new InvalidDataException("Some encoder weights were not assigned.");
                using var process = Process.GetCurrentProcess();
                Console.WriteLine($"{label} stages={ranges.Length}, branches={chain.Branches}, " +
                    $"tile={size}, time={chain.Seconds:F3}s, transfer={chain.ActivationBytes}, " +
                    $"scratch={budget.Peaks.Max() >> 20} MiB, process peak={process.PeakWorkingSet64 >> 20} MiB");
                var json = result!.Json ?? JsonElement.Parse(File.ReadAllBytes(
                    Path.Combine(root, $"stage-{ranges.Length - 1}-0", "result.bin")));
                if (json.GetArrayLength() != rows || json.EnumerateArray().Any(row => row.GetArrayLength() != shape.Width))
                    throw new InvalidDataException("Unexpected feature dimensions.");
                return json.EnumerateArray().SelectMany(row => row.EnumerateArray().Select(v => v.GetSingle())).ToArray();
            }
        }
        finally { temp.Delete(true); }
    }

    private static HashSet<string> ValidateHeader(string source, string headers, CodecEncoderGeometry shape,
        WeightSlice[] materialized)
    {
        var index = MixedPrecisionChecks.Headers(source, headers);
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(source, "config.json")));
        var spec = TensorSchema.Bind(config.RootElement, index);
        var range = new LayerRange(0, shape.Steps.Length);
        var expected = index.Where(t => spec.Network.Includes(t.Name, range)).ToDictionary(t => t.Name);
        if (!spec.Program.Supports(TaskName) || spec.Network.CodecEncoder is not { } full ||
            !full.Steps.SequenceEqual(shape.Steps) || expected.Count != materialized.Length ||
            materialized.Any(t => !expected.TryGetValue(t.Name, out var item) || t.DType != item.DType ||
                !t.Dimensions.AsSpan().SequenceEqual(item.Dimensions) || t.Length != item.Length))
            throw new InvalidDataException("Extraction diverges from original checkpoint metadata.");
        var renamed = JsonNode.Parse(config.RootElement.GetRawText())!.AsObject();
        renamed["model_type"] = "untitled";
        renamed.Remove("architectures");
        renamed.Remove("_name_or_path");
        var wrapped = index.Select(t => t with { Name = "branch." + t.Name }).ToArray();
        var altered = TensorSchema.Bind(JsonSerializer.SerializeToElement(renamed), wrapped).Network;
        if (index.Any(t => altered.BlockFor("branch." + t.Name) != spec.Network.BlockFor(t.Name)))
            throw new InvalidDataException("A repository label changed the operator assignment.");
        foreach (var step in shape.Steps)
            if (spec.Network.Includes(step.Path + "optimizer.weight", range) ||
                spec.Network.Includes(step.Path + "unused_l0", range))
                throw new InvalidDataException("Unrelated state was assigned to an encoder stage.");
        string stem = shape.Steps[0].Path + (shape.Snake ? "" : "conv.");
        var removed = index.Where(t => t.Name != stem + "weight" && t.Name != stem + "weight_v" &&
            t.Name != stem + "parametrizations.weight.original1").ToArray();
        try
        {
            var broken = TensorSchema.Bind(config.RootElement, removed);
            if (broken.Network.CodecEncoder != null)
                throw new InvalidDataException("Missing first encoder projection accepted.");
        }
        catch (NotSupportedException) { }
        Console.WriteLine($"Header {expected.Count}/{index.Length} tensors, skipped " +
            $"{index.Sum(t => t.Length) - materialized.Sum(t => t.Length)} B.");
        return [.. expected.Keys];
    }

    private static void Compare(float[] expected, float[] actual, bool exact)
    {
        double largest = 0, error = 0, signal = 0;
        for (int i = 0; i < expected.Length; i++)
        {
            double difference = Math.Abs((double)expected[i] - actual[i]);
            largest = Math.Max(largest, difference);
            error += difference * difference;
            signal += (double)expected[i] * expected[i];
        }
        double relative = Math.Sqrt(error / signal);
        Console.WriteLine($"max={largest:G5}, relL2={relative:G5}");
        if (!double.IsFinite(relative) || relative > 1e-3 || exact && largest != 0)
            throw new InvalidDataException("Partition changed encoder features.");
    }
}
