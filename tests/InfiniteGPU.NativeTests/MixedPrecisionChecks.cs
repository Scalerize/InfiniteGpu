using System.Diagnostics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static partial class MixedPrecisionChecks
{
    internal static void Run(string[] args)
    {
        if (args is ["dense-request", var decoderRoot, var digest, var samples])
        {
            DenseRequestProbe.RunAsync(decoderRoot, digest, int.Parse(samples)).GetAwaiter().GetResult();
            return;
        }
        if (args is ["dense-vector", var denseModel, var denseRuns])
        {
            CompareDenseVector(denseModel, int.Parse(denseRuns));
            return;
        }
        if (args is ["head-window", var headModel, var headBatch, var headRuns])
        {
            BenchmarkHead(headModel, int.Parse(headBatch), int.Parse(headRuns));
            return;
        }
        if (args is ["half-rows", var halfModel, var halfRuns])
        {
            CompareHalfRows(halfModel, int.Parse(halfRuns));
            return;
        }
        if (args is ["read-window", var windowModel, var windowRuns])
        {
            BenchmarkWindows(windowModel, int.Parse(windowRuns));
            return;
        }
        if (args is ["stacked-projections", var pathStack, var batchStack, var runStack, var threadsStack, var gradients])
        {
            MeasureStacked(pathStack, int.Parse(batchStack), int.Parse(runStack), int.Parse(threadsStack), bool.Parse(gradients));
            return;
        }
        if (args is ["paired-projections", var pairedPath, var pairedRuns, var pairedThreads, .. var sizes])
        {
            MeasurePairs(pairedPath, int.Parse(pairedRuns), int.Parse(pairedThreads), sizes.Length == 0 ? 2 : int.Parse(sizes.Single()));
            return;
        }
        if (args is ["ggml-bfloat", var channels, var inputs, var passes])
        {
            GgmlBench.CompareBFloat16(int.Parse(channels), int.Parse(inputs), int.Parse(passes));
            return;
        }
        if (args is ["ggml-reuse", var height, var width, var steps])
        {
            GgmlBench.CompareReads(int.Parse(height), int.Parse(width), int.Parse(steps));
            return;
        }
        if (args is ["ggml-bench", var rowCount, var columnCount, var repeats])
        {
            GgmlBench.Run(int.Parse(rowCount), int.Parse(columnCount), int.Parse(repeats));
            return;
        }
        if (args is ["gguf-http", var header, var length, var latency])
        {
            GgufHttpProbe.RunAsync(header, long.Parse(length), int.Parse(latency)).GetAwaiter().GetResult();
            return;
        }
        if (args is ["gguf-matrix", var checkpoint])
        {
            BenchmarkGguf(checkpoint).GetAwaiter().GetResult();
            return;
        }
        if (args is ["projections", var path, var task, var input, var mib, var parts, .. var options])
        {
            ProjectionChecks.Run(path, task, input, int.Parse(mib), int.Parse(parts),
                options.Length == 0 || options[0] == "-" ? null : options[0], options.Skip(1).SingleOrDefault());
            return;
        }
        if (args is ["stage-fixture", var stageFixture])
        {
            PrepareStageFixture(stageFixture).GetAwaiter().GetResult();
            return;
        }
        if (args is ["tokenizer-budget", var root, var memory])
        {
            CheckTokenizerBudget(root, int.Parse(memory));
            return;
        }
        if (args is ["tokenizer", var model, var prompt])
        {
            CheckTokenizer(model, prompt);
            return;
        }
        if (args is ["matrix", var rows, var columns])
        {
            Benchmark(int.Parse(rows), int.Parse(columns));
            return;
        }
        if (args is ["check-tower", var imageSource, var headers, var visualCheckpoint, var image, var folder, var workers,
            .. var towerOptions])
        {
            CheckTower(imageSource, headers, visualCheckpoint, image, folder, int.Parse(workers),
                towerOptions.SingleOrDefault() is { } tile ? int.Parse(tile) : null);
            return;
        }
        if (args is ["check-block", var source, var number, var tokens, var threads, .. var fixtures])
        {
            CheckBlock(source, int.Parse(number), int.Parse(tokens), int.Parse(threads), fixtures.SingleOrDefault());
            return;
        }
        if (args is ["fetch-block", var repository, var directory, var files, var block, var output])
        {
            FetchBlockAsync(repository, directory, files, int.Parse(block), output).GetAwaiter().GetResult();
            return;
        }
        if (args is ["plan", var snapshot, var pattern, .. var capacities])
        {
            var slices = Headers(snapshot, pattern);
            Plan(snapshot, slices, capacities.Select(int.Parse).ToArray());
            return;
        }
        if (args.Length != 0) throw new ArgumentException("Expected plan <snapshot> <header-glob> <capacities in MiB>.");
        Decode();
        DecoderAsync().GetAwaiter().GetResult();
        VisionAsync().GetAwaiter().GetResult();
    }

    internal static WeightSlice[] Headers(string snapshot, string pattern)
    {
        string[] paths = Directory.GetFiles(Path.GetDirectoryName(Path.GetFullPath(pattern))!,
            Path.GetFileName(pattern)).Order(StringComparer.Ordinal).ToArray();
        if (paths.Length == 0) throw new FileNotFoundException("No checkpoint headers.");
        var index = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        for (int i = 0; i < paths.Length; ++i)
        {
            byte[] metadata = File.ReadAllBytes(paths[i]);
            if (metadata.Length >= 8 && System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(metadata) == metadata.Length - 8L)
                metadata = metadata[8..];
            using var json = JsonDocument.Parse(metadata);
            long bytes = json.RootElement.EnumerateObject().Where(e => !e.NameEquals("__metadata__"))
                .Max(e => e.Value.GetProperty("data_offsets")[1].GetInt64());
            var file = Path.Combine(snapshot, paths.Length == 1 ? "model.safetensors" :
                $"model-{i + 1:00000}-of-{paths.Length:00000}.safetensors");
            SafeTensorArchive.ParseHeader(index, file, metadata, checked(bytes + metadata.Length + 8));
        }
        return index.Values.ToArray();
    }

    private const long MiB = 1L << 20;
    private static void Plan(string snapshot, WeightSlice[] slices, int[] capacities)
    {
        long start = Stopwatch.GetTimestamp();
        using var config = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(snapshot, "config.json")));
        var spec = TensorSchema.Bind(config.RootElement, slices);
        var model = spec.Network;
        var index = new BlockMatrixIndex(slices);
        var encoded = slices.Where(t => index.For(t.Name)?.Values == t)
            .GroupBy(t => index.For(t.Name)!.Encoding);
        var files = new DirectoryInfo(snapshot).GetFiles().Where(f => !f.Name.Contains(".safetensors.", StringComparison.Ordinal) &&
            !f.Name.EndsWith(".safetensors", StringComparison.Ordinal)).ToArray();
        long metadata = files.Sum(f => f.Length);
        long vocabulary = files.Where(f => f.Name == "tokenizer.json").Sum(f => f.Length);
        var layout = model.Measure(slices, metadata).WithAllocationMargin(15);
        var workspace = PipelinePlanner.EstimateWorkspace(layout, 16, 1, 1, 0);
        for (int i = 0; i < workspace.Length; i++)
            if (model.UsesTokenizer(new(i, 1))) workspace[i] += vocabulary * 16;
        var devices = capacities.Select((m, i) => new PipelineDevice(new Guid(i + 1, 0, 0, new byte[8]),
            m * MiB, 64L << 30, 20, 100, 1, false)).ToArray();
        var stages = new DevicePlanner(layout, 256 * MiB, workspace, devices, 0, 0).Plan(0, 0, 256, 1);
        long elapsed = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine($"{spec.Program.Implementation}, {slices.Length} tensors ({slices.Sum(t => t.Length)} bytes), " +
            $"{string.Join(", ", encoded.Select(g => g.Key + "=" + g.Count()))}, {model.Blocks} blocks, " +
            $"{stages.Length} placements in {elapsed}ms. Capacities {string.Join(", ", capacities)} MiB.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int next = 0;
        foreach (var placement in stages)
        {
            var stage = placement.Stage;
            var assigned = slices.Where(t => model.Includes(t.Name, stage.Range)).ToArray();
            if (stage.Range.Start != next || stage.MemoryBytes > placement.MemoryLimit ||
                assigned.Any(t => !seen.Add(t.Name)) || assigned.Sum(t => t.Length) + metadata != stage.DownloadBytes)
                throw new InvalidDataException("A stage violates its budget or its tensor range.");
            next = stage.Range.End;
            int worker = Array.FindIndex(devices, d => d.Id == placement.PreferredDevice);
            Console.WriteLine($"  [{stage.Range.Start,3}..{next,3}) PC{worker + 1} {assigned.Length,3} tensors, " +
                $"{(stage.DownloadBytes - metadata) / (double)MiB,8:F2} MiB weights, {stage.MemoryBytes / (double)MiB,8:F2} MiB peak.");
        }
        if (next != model.Blocks || seen.Count != slices.Length) throw new InvalidDataException("Incomplete placement.");
        Console.WriteLine($"Exactly once: {seen.Count} tensors, {stages.Sum(p => p.Stage.DownloadBytes - metadata)} bytes, " +
            $"{stages.Select(p => p.PreferredDevice).Distinct().Count()} distinct simulated PCs.");
        if (model.Gated != null)
        {
            PlanDecoder(model.Gated, slices, capacities, vocabulary);
            var budget = new GenerationBudget(16, 8, 128);
            var feedback = new DevicePlanner(layout, 256 * MiB, workspace, devices, 0, 0)
                .Plan(0, 0, 256, 1, budget);
            var tail = feedback[^1].Stage;
            if (tail.Range.Start > model.Gated.Embedding || tail.Range.End != model.Blocks ||
                feedback.Sum(p => p.Stage.DownloadBytes - metadata) != slices.Sum(t => t.Length) ||
                feedback.Any(p => p.Stage.MemoryBytes > p.MemoryLimit))
                throw new InvalidDataException("A feedback stage split the decoder or omitted its disk requirements.");
            Console.WriteLine($"Multimodal feedback, {feedback.Length} stages. Last interval [{tail.Range.Start}..{tail.Range.End}) " +
                $"{tail.DownloadBytes / (double)MiB:F1} MiB disk with metadata, {tail.MemoryBytes / (double)MiB:F1} MiB peak.");
            const long disk = 8L << 30;
            if (layout.Blocks.Length >= 4 && layout.Blocks.All(b => b.Transfer + metadata <= disk))
            {
                var limited = devices.Select(d => d with { DiskBytes = disk }).ToArray();
                var planner = new DevicePlanner(layout, 256 * MiB, workspace, limited, 0, 0);
                var parts = planner.Plan(0, 4, 256, 1, budget with { MaxNewTokens = 1 });
                if (parts.Length < 4 || parts.Any(p => p.Stage.DownloadBytes > disk || p.Stage.MemoryBytes > p.MemoryLimit) ||
                    parts.Sum(p => p.Stage.DownloadBytes - metadata) != slices.Sum(t => t.Length))
                    throw new InvalidDataException("A streamed stage exceeds the simulated disk.");
                Console.WriteLine($"4 requested stages, 8 GiB each: {string.Join(", ", parts.Select(p =>
                    $"[{p.Stage.Range.Start}..{p.Stage.Range.End}) {p.Stage.DownloadBytes / (double)MiB:F1} MiB"))}.");
            }
        }
    }

    private static void PlanDecoder(GatedDecoderGeometry model, WeightSlice[] slices, int[] capacities, long vocabulary)
    {
        var decoder = DecoderConfig.FromGated(model.TextConfig, slices);
        var wire = JsonSerializer.SerializeToUtf8Bytes(decoder, JsonSerializerOptions.Web);
        var copy = JsonSerializer.Deserialize<DecoderConfig>(wire, JsonSerializerOptions.Web)!;
        copy.Validate();
        if (copy.Shape != decoder.Shape) throw new InvalidDataException("Lost decoder geometry on the wire.");
        var map = slices.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var job = new Workload(128, 16, SourceWeightBytes: decoder.SourceWeightBytes, InferenceOnly: true)
            .WithTokenizer(vocabulary, 16);
        var offers = capacities.Select((m, i) => new WorkerOffer($"PC{i + 1}", m * MiB, 20e9, 100e6, .001,
            Cached: false, CacheLimitBytes: 64L << 30)).ToArray();
        long start = Stopwatch.GetTimestamp();
        var plan = PipelinePlanner.Plan(copy.Shape, job, offers, capacities.Length);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var names = new HashSet<string>();
        long total = 0;
        Console.WriteLine($"Text-only path, {plan.Stages.Count} simulated stages, {ms:F1} ms planning, {wire.Length} B decoder descriptor.");
        foreach (var placement in plan.Stages)
        {
            long bytes = 0;
            foreach (var expected in WeightLayout.ForStage(copy.Shape, placement.Layers, false))
            {
                if (!names.Add(expected.Name)) throw new InvalidDataException("Repeated projections.");
                var weight = map[expected.Name];
                weight.Validate(expected);
                bytes += weight.Length;
            }
            if (PipelinePlanner.StoredBytes(copy.Shape, job, placement.Layers) != bytes)
                throw new InvalidDataException("Decoder storage plan differs from the archive.");
            total += bytes;
            Console.WriteLine($"  [{placement.Layers.Start}..{placement.Layers.End}) {placement.Worker} " +
                $"{bytes / (double)MiB:F2} MiB weights, " +
                $"{PipelinePlanner.DiskBytes(copy.Shape, job, placement.Layers) / (double)MiB:F2} MiB disk, " +
                $"{placement.PeakBytes / (double)MiB:F2} MiB peak.");
        }
        if (slices.Any(t => names.Contains(t.Name) == t.Name.StartsWith("model.vision_", StringComparison.Ordinal)))
            throw new InvalidDataException("Text-only run requested a visual tensor or missed language weights.");
        Console.WriteLine($"Text-only assignment: {names.Count} distinct tensors, {total} bytes, no tower weights.");
    }

    private static void Decode()
    {
        byte[] packed = [0x10, 0x32, 0x54, 0x76, 0x98, 0xba, 0xdc, 0xfe];
        float[] actual = new float[32];
        BlockMatrixReader.DecodeNvFp4([.. packed, .. packed], [0x38, 0x40], 0.5f, actual);
        float[] expected = [0, .5f, 1, 1.5f, 2, 3, 4, 6, 0, -.5f, -1, -1.5f, -2, -3, -4, -6];
        if (!actual.SequenceEqual(expected.Select(v => v / 2).Concat(expected)))
            throw new InvalidDataException("NVFP4 values, signed nibble order, or scaling.");
        byte[] values = [0, 1, 7, 8, 0x38, 0x40, 0x7e, 0xfe];
        BlockMatrixReader.DecodeMxFp8([.. values, .. values, .. values, .. values], [126], actual);
        float[] unit = [0, 1f / 512, 7f / 512, 1f / 64, 1, 2, 448, -448];
        if (!actual.SequenceEqual(Enumerable.Range(0, 32).Select(i => unit[i % 8] * .5f)))
            throw new InvalidDataException("E4M3FN or E8M0 scale.");
        Console.WriteLine("NVFP4 low/high, static and group scales, MXFP8 including subnormals OK.");
    }
}
