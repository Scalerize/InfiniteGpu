using InfiniteGPU.Compute.Speech;
using InfiniteGPU.Language.Transformer;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using InfiniteGPU.Pipelines.Vision;
using SkiaSharp;
using static TorchSharp.torch;

internal static class DualAttentionChecks
{
    private const long MiB = 1 << 20;

    internal static async Task RunAsync(string[] args, CancellationToken ct)
    {
        if (args is not ([] or [_, _] or [_, _, "--mono"] or [_, _, "--plan", _]))
            throw new ArgumentException("Expected dual-attention [image snapshot [--mono | --plan new-folder]].");
        string? export = args.Length == 4 ? Path.GetFullPath(args[3]) : null;
        if (export != null && (File.Exists(export) || Directory.Exists(export)))
            throw new ArgumentException("The optional sandbox fixture folder must be new.");
        long count = Tensor.TotalCount;
        CheckDecoderRestrictions();
        var prompts = JsonSerializer.Deserialize<DualAttentionPrompts>(
            """{"task_prompts_without_inputs":{"<CAPTION>":"Describe"},"task_prompts_with_input":{"<FIND>":"Find {input}."}}""")!;
        if (prompts.Expand("") != "Describe" || prompts.Expand("<FIND>trees") != "Find trees." ||
            prompts.Expand("custom prompt") != "custom prompt")
            throw new InvalidDataException("The image processor ignored its prompt templates.");
        var work = Directory.CreateTempSubdirectory("InfiniteGPU-DualAttention-");
        try
        {
            if (args.Length > 0) await CompareAsync(work, args[0], args[1], false, args.Length == 3, ct, export);
            else foreach (bool nested in new[] { true, false })
                await FixtureAsync(work.CreateSubdirectory(nested ? "nested" : "direct"), nested, ct);
        }
        finally { work.Delete(true); }
        if (Tensor.TotalCount != count) throw new InvalidDataException("A visual language model retained tensors.");
    }

    private static void CheckDecoderRestrictions()
    {
        Compare(new(), 1, [1, 4], 3);
        Compare(new(), 2, [1, 4, 1, 3, 1], 2);
        Compare(new(), 3, [0, 1, 4, 0, 1], 3);
        Compare(new(), 3, [4, 4, 4], 3);
        Compare(new() { NoRepeatNgramSize = 0 }, 3, [4, 4, 4], 4);
        Compare(new() { NoRepeatNgramSize = 3 }, 0, [4, 4, 4], 3);
        Compare(new() { SuppressTokens = [4], BeginSuppressTokens = [3] }, null, [0], 2);
        Compare(new() { SuppressTokens = [4], BeginSuppressTokens = [3] }, null, [0, 2], 3);
        Compare(new() { NoTimestampsTokenId = 3 }, null, [0], 2);

        static void Compare(GenerationSettings settings, int? model, long[] history, int expected)
        {
            using var scope = NewDisposeScope();
            var mask = new DecoderRestrictions(settings, model, history.Length);
            foreach (long value in history) mask.Observe(value);
            if (mask.Select(arange(5, dtype: ScalarType.Float32), history.Length == 1) != expected)
                throw new InvalidDataException("Incorrect token constraint.");
        }
    }

    private static async Task FixtureAsync(DirectoryInfo work, bool nested, CancellationToken ct)
    {
        set_num_threads(1);
        string image = Path.Combine(work.FullName, "sample.png");
        using (var picture = new SKBitmap(14, 10))
        using (var stream = File.Create(image))
        {
            for (int y = 0; y < picture.Height; ++y)
            for (int x = 0; x < picture.Width; ++x)
                picture.SetPixel(x, y, new SKColor((byte)(13 * x), (byte)(21 * y), (byte)(9 * x + 5 * y)));
            picture.Encode(stream, SKEncodedImageFormat.Png, 100);
        }
        string model = work.CreateSubdirectory("snapshot").FullName;
        new ImageClassificationFixture().DualAttention(model, nested);
        using var description = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(model, "config.json"), ct));
        var tensors = new SafeTensorArchive(model).Tensors;
        var geometry = TensorSchema.Bind(description.RootElement, tensors).Network.DualAttention!;
        Reject("""{"size":{"height":46,"width":48}}""", DualAttentionGeometry.IncompatibleGrid);
        Reject("""{"size":{"height":10,"width":14},"image_seq_length":14}""", DualAttentionGeometry.IncompatibleTokens);
        Reject("""{"size":{"shortest_edge":48}}""", DualAttentionGeometry.MissingProcessor);
        var centered = geometry.WithProcessor(JsonSerializer.SerializeToElement(new
            { size = new { shortest_edge = 30 }, do_center_crop = true, crop_size = 12 }));
        if (centered.Height != 12 || centered.Width != 12 || centered.ImageTokens != 10)
            throw new InvalidDataException("Wrong center crop dimensions.");

        void Reject(string metadata, string reason)
        {
            try { geometry.WithProcessor(JsonSerializer.Deserialize<JsonElement>(metadata)); }
            catch (NotSupportedException error) when (error.Message == reason) { return; }
            throw new InvalidDataException("An incompatible image processor was accepted.");
        }

        foreach (var t in new[] { "channel_attn.", "image_projection", "decoder.layers.0.encoder_attn.q_proj.weight" })
        {
            try { TensorSchema.Bind(description.RootElement, tensors.Where(w => !w.Name.Contains(t, StringComparison.Ordinal)).ToArray()); }
            catch (NotSupportedException) { continue; }
            throw new InvalidDataException("A missing component was accepted.");
        }
        await CompareAsync(work, image, model, true, true, ct);
        await TransferAudit.VerifyAsync(model, 5, [], ct);
        foreach (var (name, message) in new[] { ("tokenizer.json", TensorProgram.MissingTokenizer),
                    ("preprocessor_config.json", DualAttentionGeometry.MissingProcessor) })
        {
            File.Delete(Path.Combine(model, name));
            using var hub = new HubClient(new RepositoryFixture(model));
            try { await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct); }
            catch (NotSupportedException e) when (e.Message == message) { continue; }
            throw new InvalidDataException("Missing model metadata was not rejected.");
        }
    }

    private static async Task CompareAsync(DirectoryInfo work, string image, string snapshot, bool synthetic, bool mono,
        CancellationToken ct, string? export = null)
    {
        using var hub = new HubClient(new RepositoryFixture(snapshot));
        var policy = new HubReadPolicy();
        var bundle = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct), policy, ct);
        var layout = bundle.Layout!;
        var network = layout.Network;
        var model = network.DualAttention ?? throw new InvalidDataException("Missing dual attention model.");
        if (!bundle.Supports("image-text-to-text") || !bundle.Supports("image-to-text") ||
            network.IndependentWindows("image-text-to-text") || model.Height == 0 || model.Width == 0)
            throw new InvalidDataException("Invalid dual attention capabilities.");
        int threads = synthetic ? 1 : 2;
        var limits = new PipelineRuntimeLimits();
        var job = new PipelineJob(bundle.Repository, bundle.Revision, "image-text-to-text", bundle.Bytes, [], [],
            synthetic ? 5 : 32, PipelineBundle.Runtime, limits);
        var inputs = new Dictionary<string, JsonElement> { ["prompt"] = JsonSerializer.SerializeToElement(synthetic ? "v3 v4" : "<CAPTION>") };
        var worker = work.CreateSubdirectory("worker");
        File.Copy(image, Path.Combine(worker.FullName, "input.image"));
        var folder = worker.CreateSubdirectory("model");
        PipelineReply? baseline = null;
        float[]? projected = null;
        if (mono)
        {
            await hub.MaterializeAsync(bundle, new(0, model.Blocks), policy, folder.FullName, ct);
            baseline = PipelineRunner.Run(worker.FullName, new(threads, new(job, inputs)), ct);
            if (synthetic)
            {
                using var guard = inference_mode();
                using var weights = new ModelWeights(new SafeTensorArchive(folder.FullName), ct);
                projected = DualAttentionReference.Project(new(worker.FullName, folder.FullName, weights,
                    new(job, inputs), limits, ct), model);
            }
            Console.WriteLine($"Single {baseline.Seconds:F3}s: {baseline.Text}");
            folder.Delete(true);
        }

        int tile = synthetic ? 2 : limits.PrefillChunkTokens;
        job = job with { Limits = limits with { PrefillChunkTokens = tile } };
        var workspace = model.Workspace(new FileInfo(image).Length, limits.MaxImagePixels, tile, job.MaxNewTokens);
        for (int i = 0; i < model.Blocks; i++)
            if (network.UsesTokenizer(new(i, 1))) workspace[i] += bundle.VocabularyBytes * 16;
        var plan = synthetic ? null : Plan(layout, workspace);
        if (export != null)
        {
            await ExportAsync(hub, bundle, policy, export, image, job, inputs, plan!, threads, ct);
            return;
        }
        var stages = PipelinePlanner.PlaceBlocks(layout, 0, long.MaxValue, model.Blocks, model.Blocks, workspace)
            .Select(s => new PipelineStage(s.Range.Start, s.Range.Count, s.MemoryBytes, s.DownloadBytes)
                { StreamFromBytes = synthetic ? 1 : 0 }).ToArray();
        long threshold = plan?[^1].StreamFromBytes ?? 0;
        long bytes = 0, transfers = 0;
        double seconds = 0;
        var assigned = new HashSet<string>();
        for (int i = 0; i < stages.Length; i++)
        {
            var range = new LayerRange(i, 1);
            folder.Create();
            await hub.MaterializeAsync(bundle, range, policy, folder.FullName, ct);
            var part = new SafeTensorArchive(folder.FullName);
            if (File.Exists(Path.Combine(folder.FullName, "tokenizer.json")) != network.UsesTokenizer(range) ||
                part.Tensors.Sum(t => t.Length) != layout.Blocks[i].Transfer)
                throw new InvalidDataException("Incorrect tokenizer or weight volume.");
            foreach (var t in part.Tensors)
            {
                if (!network.Includes(t.Name, range) || !assigned.Add(t.Name) && network.BlockFor(t.Name) != PipelineNetwork.BothEnds)
                    throw new InvalidDataException("Unexpected weight.");
                bytes += t.Length;
            }
            PipelineReply Run() => PipelineRunner.Run(worker.FullName, new(threads, new(job, inputs, new(stages, i))), ct);
            var reply = Run();
            seconds += reply.Seconds;
            if (i + 1 == stages.Length)
            {
                if (reply.Text == null || reply.InputUnits <= model.ImageTokens || reply.OutputUnits > job.MaxNewTokens)
                    throw new InvalidDataException("Missing caption.");
                if (baseline != null) Compare(baseline, reply);
                Console.WriteLine($"Decoder {reply.Seconds:F3}s, {reply.InputUnits} input, {reply.OutputUnits} generated: {reply.Text}");
                if (threshold > 0)
                {
                    stages[i] = stages[i] with { StreamFromBytes = threshold };
                    var streamed = Run();
                    Compare(reply, streamed);
                    Console.WriteLine($"PASS streamed decoder at {threshold}B in {streamed.Seconds:F3}s, identical tokens.");
                }
            }
            else
            {
                string output = Path.Combine(worker.FullName, "result.bin");
                long length = new FileInfo(output).Length;
                if (reply.Format != "igpa" || length > model.TransferBytes(i) || i <= model.Projection && length != model.TransferBytes(i))
                    throw new InvalidDataException("Image or text transfer exceeds its budget.");
                if (projected != null && i == model.Projection) CompareProjection(output, projected);
                transfers += length;
                File.Move(output, Path.Combine(worker.FullName, "input.activation"), true);
            }
            if (!synthetic && (i == model.Projection || i == model.Blocks - 2))
                Console.WriteLine($"Through block {i}, {seconds:F3}s elapsed, {transfers}B activations.");
            folder.Delete(true);
        }
        if (assigned.Count != bundle.Index!.Count(t => network.Includes(t.Name, new(0, network.Blocks))))
            throw new InvalidDataException("Skipped a model weight.");
        Console.WriteLine($"PASS {assigned.Count} tensors, {stages.Length} stages, {bytes}B weights, " +
            $"{transfers}B activation, {seconds:F3}s staged, {System.Diagnostics.Process.GetCurrentProcess().PeakWorkingSet64 / (double)MiB:F1} MiB process peak.");
    }

    private static DeviceStage[] Plan(PipelineLayout layout, long[] workspace)
    {
        var devices = new[] { 512, 504 }.Select(m => new PipelineDevice(Guid.NewGuid(), m * MiB,
            64L << 30, 20, 200, 1, false)).ToArray();
        var planner = new DevicePlanner(layout.WithAllocationMargin(15), 256 * MiB, workspace, devices, 0, 0);
        var stages = planner.PlanWithStreaming(0, 0, layout.Network.Blocks, 1);
        var last = stages[^1];
        if (stages.Any(s => s.Stage.MemoryBytes > s.MemoryLimit))
            throw new InvalidDataException("Capacity exceeded.");
        if (256 * MiB + workspace[^1] + layout.Blocks[^1].Resident > devices.Max(d => d.MemoryBytes) &&
            last.StreamFromBytes == 0) throw new InvalidDataException("Oversized decoder remained resident.");
        Console.WriteLine($"Planned {stages.Length} stages, decoder {last.Stage.MemoryBytes / (double)MiB:F2} MiB, " +
            $"streaming from {last.StreamFromBytes}B.");
        return stages;
    }

    private static async Task ExportAsync(HubClient hub, PipelineBundle bundle, HubReadPolicy policy, string root, string image,
        PipelineJob job, Dictionary<string, JsonElement> inputs, DeviceStage[] plan, int threads, CancellationToken ct)
    {
        string DirectoryFor(string name) => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
        var stages = plan.Select(s => new PipelineStage(s.Stage.Range.Start, s.Stage.Range.Count,
            s.Stage.MemoryBytes, s.Stage.DownloadBytes) { StreamFromBytes = s.StreamFromBytes }).ToArray();
        var chain = new OfflineStageChain(job, inputs, stages, 1, threads, true, DirectoryFor,
            work => File.Copy(image, Path.Combine(work, "input.image")));
        long transferred = 0;
        for (int i = 0; i < plan.Length; ++i)
        {
            var assignment = plan[i];
            var range = assignment.Stage.Range;
            string local = DirectoryFor($"weights-stage-{i}");
            await hub.MaterializeAsync(bundle, range, policy, local, ct);
            var part = new SafeTensorArchive(local);
            if (part.Tensors.Any(t => !bundle.Network!.Includes(t.Name, range)) ||
                File.Exists(Path.Combine(local, "tokenizer.json")) != bundle.Network!.UsesTokenizer(range))
                throw new InvalidDataException("A stage received unassigned model data.");
            long bytes = part.Tensors.Sum(t => t.Length);
            transferred += bytes;
            Console.WriteLine($"[{range.Start},{range.End}) estimated {assignment.Stage.MemoryBytes / (double)MiB:F2} MiB " +
                $"under {assignment.MemoryLimit / (double)MiB:F0} MiB, stream from {assignment.StreamFromBytes}B, {bytes}B weights.");
            var reply = chain.Run(i, local, true, ct);
            if (i == plan.Length - 1)
            {
                if (string.IsNullOrEmpty(reply.Text)) throw new InvalidDataException("No caption.");
                Console.WriteLine($"PASS {plan.Length} stages {transferred}B weights, {chain.ActivationBytes}B activations, " +
                    $"{chain.Seconds:F3}s total. {reply.Text}");
            }
        }
    }

    private static void Compare(PipelineReply a, PipelineReply b)
    {
        if (a.Text != b.Text || a.InputUnits != b.InputUnits || a.OutputUnits != b.OutputUnits)
            throw new InvalidDataException("Caption changed across a stage boundary.");
    }

    private static void CompareProjection(string file, float[] expected)
    {
        var result = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(file).AsSpan(33)).ToArray();
        float error = result.Zip(expected, (a, b) => Math.Abs(a - b)).Max();
        if (result.Length != expected.Length || !float.IsFinite(error) || error > 2e-5f)
            throw new InvalidDataException($"Incorrect visual prefix error {error}.");
        Console.WriteLine($"PASS projected features match dense reference, max error {error:G5}.");
    }
}
