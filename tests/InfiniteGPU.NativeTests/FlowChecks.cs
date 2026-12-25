using System.Diagnostics;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Pipelines.Geometry;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static class FlowChecks
{
    internal static void Run(string[] args)
    {
        if (args is ["replay", var directory, var stage, .. var options])
        {
            FlowReplay.Run(directory, int.Parse(stage), options);
            return;
        }
        if (args is ["stage", var folder, var block, var rows, var stream, var settings, .. var reference])
        {
            FlowStageChecks.Run(folder, int.Parse(block), int.Parse(rows), long.Parse(stream), settings, reference.SingleOrDefault());
            return;
        }
        if (args is ["inspect", var metadata, var conditionTokens])
        {
            Inspect(metadata, int.Parse(conditionTokens));
            return;
        }
        int threads = args.Length >= 2 ? int.Parse(args[1]) : 1;
        if (threads <= 0) throw new ArgumentOutOfRangeException(nameof(args));
        set_num_threads(threads);
        using var disableGradients = no_grad();
        long baseline = Tensor.TotalCount;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Flow-");
        try
        {
            if (args is ["profile", _, var tile])
            {
                Profile(root, threads, int.Parse(tile));
            }
            else if (args.Length == 0)
            {
                var config = new FlowConfiguration(18, 6, 9, 7, 16, 2, 3, 1, 2, 1, 3, .04, 1.7, .125, true);
                var baselineCase = root.CreateSubdirectory("baseline");
                Compare(baselineCase, config, false);
                CheckTransformLifetime(baselineCase, config);
                Compare(root.CreateSubdirectory("patches"), config with
                {
                    PatchSize = 3, HiddenSize = 12, NumHeads = 3,
                    TimeEndTokens = 0, TimeDeltaTokens = 0, UseEma = false
                }, true);
                Compare(root.CreateSubdirectory("no-time"), config with
                {
                    TimeStartTokens = 0, TimeEndTokens = 0, TimeDeltaTokens = 0
                }, false);
                var grouped = config with { HiddenSize = 72, Expansion = 144, NumHeads = 9, NumLatent = 192 };
                if (grouped.AttentionLayout(2).HeadsPerGroup != 2 || grouped.AttentionLayout(3).HeadsPerGroup != 0)
                    throw new InvalidDataException("A small attention budget did not select the expected layout.");
                for (int i = 1; i < 32; ++i)
                    if (grouped.WorkspaceBytes(1, i) > grouped.WorkspaceBytes(1, i + 1))
                        throw new InvalidDataException("Attention workspace must be monotone.");
                Compare(root.CreateSubdirectory("grouped"), grouped, false);
            }
            else throw new ArgumentException("Expected flow-checks [profile threads rows | inspect metadata conditionTokens | " +
                "stage folder block rows streamBytes settings [reference] | replay capture stage [--layers n] [--heads n] " +
                "[--project rows] [--isolate true] [--reference file]].");
        }
        finally { root.Delete(true); }

        if (Tensor.TotalCount != baseline) throw new InvalidOperationException("The flow stage retained tensors.");
    }

    private static void Inspect(string metadata, int conditionTokens)
    {
        var archive = TorchStateDictionary.Read(File.ReadAllBytes(metadata));
        var hyper = archive.Description!.Value.GetProperty("hyper_parameters");
        var slices = archive.Tensors.Select(entry => new WeightSlice(entry.Key, entry.Value.Storage.Key, 0,
            entry.Value.Count * entry.Value.Storage.Width, entry.Value.Storage.DType, entry.Value.Dimensions)).ToArray();
        var layout = FlowConfiguration.FromWeights(slices, hyper, conditionTokens);
        var selected = slices.Where(t => layout.BlockOf(t.Name) >= 0).ToArray();
        if (selected.DistinctBy(t => t.File).Count() != selected.Length ||
            selected.Select(t => layout.BlockOf(t.Name)).Distinct().Count() != layout.BlockCount)
            throw new InvalidDataException("A tied storage was charged twice or some blocks were never assigned.");
        long workspace = Enumerable.Range(0, layout.BlockCount).Max(block => layout.WorkspaceBytes(block, 256));
        Console.WriteLine($"PASS {layout.BlockCount} flow blocks, {selected.Length} tensors, {selected.Sum(t => t.Length)} bytes, " +
            $"peak scratch {workspace} bytes, state {layout.TransferBytes(1)} bytes.");
    }

    private static StageContext Context(string directory, ModelWeights weights, PipelineRuntimeLimits limits,
        PipelinePartition? partition = null)
    {
        var job = new PipelineJob("test/flow", "", "image-to-3d", 0, [], [], 1, PipelineBundle.Runtime, limits);
        return new(directory, directory, weights, new PipelineParameters(job, [], partition), limits, CancellationToken.None);
    }

    private static void Compare(DirectoryInfo root, FlowConfiguration config, bool packed)
    {
        using var scope = NewDisposeScope();
        var limits = new PipelineRuntimeLimits { DiffusionSeed = 1234567, PrefillChunkTokens = 5 };
        var fixture = new FlowFixture(config);
        fixture.Write(root.FullName, pack: packed);
        using var weights = new ModelWeights(new SafeTensorArchive(root.FullName), CancellationToken.None);
        var full = Context(root.FullName, weights, limits);
        using var random = new Generator(129, CPU);
        var image = randn(1, config.ConditionTokens, config.DimCondition, generator: random);
        CompareInterior(root, config, weights, limits, random);
        var expected = FlowReference.Calculate(weights, config, fixture.Prefix, image, limits.DiffusionSeed.Value);
        var actual = new FlowGenerator(full, config).Run(1, image.clone())
            ?? throw new InvalidDataException("Missing direct flow prediction.");
        var error = (expected - actual).abs().max().item<float>();
        if (!float.IsFinite(error) || error > 2e-5) throw new InvalidDataException($"Flow reference error {error}.");

        float streamedError = 0;
        using (var streamed = new ModelWeights(new SafeTensorArchive(root.FullName), CancellationToken.None, streamFromBytes: 1))
        {
            string projection = fixture.Prefix + "cond_embedder.y_proj.fc1";
            var features = weights.Linear(image, projection);
            foreach (var reader in new[] { weights, streamed })
            {
                var middle = reader.ProjectRows(image, projection, 1, config.HiddenSize - 2);
                var difference = (middle - features.narrow(-1, 1, config.HiddenSize - 2)).abs().max().item<float>();
                if (!float.IsFinite(difference) || difference > 2e-5)
                    throw new InvalidDataException("A packed projection read the wrong channels.");
                Reject(() => reader.ProjectRows(image, projection, -1, 1));
                Reject(() => reader.ProjectRows(image, projection, 0, 0));
                Reject(() => reader.ProjectRows(image, projection, config.HiddenSize, 1));
                Reject(() => reader.ProjectRows(image, projection, int.MaxValue, int.MaxValue));
                string position = fixture.Prefix + "pos_mtx";
                int width = config.HiddenSize;
                var target = empty([2, width], ScalarType.Float32);
                reader.CopyRows(position, 1, target);
                if (!target.bytes.SequenceEqual(weights[position].narrow(0, 1, 2).bytes))
                    throw new InvalidDataException("A streamed table changed a position.");
                Reject(() => reader.CopyRows(position, -1, target));
                Reject(() => reader.CopyRows(position, config.Patches - 1, target));
                Reject(() => reader.CopyRows(position, int.MaxValue, target));
                Reject(() => reader.CopyRows(position, 0, target.flatten()));
                Reject(() => reader.CopyRows(position, 0, target.view(1, width * 2)));
                Reject(() => reader.CopyRows(position, 0, empty([2, width], ScalarType.Int32)));
                Reject(() => reader.CopyRows(position, 0, empty([width, 2]).transpose(0, 1)));
                Reject(() => reader.CopyRows(projection + ".bias", 0, target));
            }
            foreach (int rows in new[] { 1, 2, config.HiddenSize / config.NumHeads })
            {
                using var pass = NewDisposeScope();
                var context = Context(root.FullName, streamed, limits with { PrefillChunkTokens = rows });
                var prediction = new FlowGenerator(context, config).Run(1, image.clone())
                    ?? throw new InvalidDataException("Missing streamed flow prediction.");
                var deviation = (expected - prediction).abs().max().item<float>();
                if (!float.IsFinite(deviation) || deviation > 2e-5)
                    throw new InvalidDataException($"Streamed projection error {deviation} at tile {rows}.");
                streamedError = Math.Max(streamedError, deviation);
            }
        }

        int count = 2 + config.NumSharedBlocks;
        var stages = Enumerable.Range(0, count + 2).Select(i => new PipelineStage(i, 1, 1, 1)).ToArray();
        var previous = root.FullName;
        using (var stream = new ActivationStream(Context(previous, weights, limits, new(stages, 0)), true))
            stream.Write(image);

        for (int i = 0; i < count; ++i)
        {
            var next = root.CreateSubdirectory($"worker{i}").FullName;
            File.Move(Path.Combine(previous, "result.bin"), Path.Combine(next, "input.activation"));
            fixture.Write(next, i, packed);
            using var partial = new ModelWeights(new SafeTensorArchive(next), CancellationToken.None);
            var context = Context(next, partial, limits, new(stages, i + 1));
            if (i == 1)
            {
                Reject(() => new FlowGenerator(context with { Limits = limits with { DiffusionSeed = 42 } }, config)
                    .Run(1, null));
            }
            if (new FlowGenerator(context, config).Run(1, null) is not null)
                throw new InvalidDataException("Unexpected tensor crossed a worker boundary.");
            if (new FileInfo(context.OutputPath).Length != config.TransferBytes(i))
                throw new InvalidDataException("Unexpected activation storage.");
            previous = next;
        }
        File.Move(Path.Combine(previous, "result.bin"), Path.Combine(root.FullName, "input.activation"));
        using var input = new ActivationStream(Context(root.FullName, weights, limits, new(stages, count + 1)), false);
        var result = input.Read(1)[0];
        input.ExpectEnd();
        var splitError = (result - actual).abs().max().item<float>();
        if (!float.IsFinite(splitError) || splitError > 2e-5 || !packed && !result.bytes.SequenceEqual(actual.bytes))
            throw new InvalidDataException($"Partitioning changed the prediction by {splitError:E3}.");

        Reject(() => new FlowGenerator(full, config with { PatchSize = 0 }).Run(1, image));
        Reject(() => new FlowGenerator(full, config with { NumHeads = 0 }).Run(1, image));
        Reject(() => new FlowGenerator(full, config).Run(1, image.narrow(1, 0, 1)));
        Console.WriteLine($"PASS flow, {count} partial checkpoints, patch {config.PatchSize}, packed {packed}, " +
            $"dense max error {error:E2}, streamed max error {streamedError:E2}, partitioned max error {splitError:E2}.");
    }

    private static void CompareInterior(DirectoryInfo root, FlowConfiguration config, ModelWeights weights,
        PipelineRuntimeLimits limits, Generator random)
    {
        using var scope = NewDisposeScope();
        int rows = config.HiddenSize / config.NumHeads;
        var layout = config.AttentionLayout(rows);
        PipelineStage[] stages = [new(0, 2, 1, 1), new(2, config.NumSharedBlocks, 1, 1),
            new(2 + config.NumSharedBlocks, 1, 1, 1)];
        var context = Context(root.FullName, weights, limits with { PrefillChunkTokens = rows }, new(stages, 1));
        var blocks = new FlowTransformer(context, config, config.Prefix);
        var original = randn(1, config.Tokens, config.HiddenSize, generator: random);
        var state = original.clone();
        var grouped = config.AttentionLayout(1).HeadsPerGroup > 0 ? original.clone() : null;
        var query = empty_like(state);
        var key = empty_like(state);
        var value = empty_like(state);
        for (int i = 0; i < config.NumSharedBlocks; ++i)
        {
            string path = $"{config.Prefix}shared_blocks.{i}.";
            int length = i == config.NumSharedBlocks - 1 ? config.Patches : config.Tokens;
            blocks.Project(original, query, key, value, path, config.Tokens, layout.ProjectionRows);
            blocks.Attend(original, query, key, value, path, length, layout.AttentionRows);
            blocks.FeedForward(original, path, length, layout.ProjectionRows);
        }
        blocks.Apply(state, 0, config.NumSharedBlocks);
        float error = (original - state).abs().max().item<float>();
        if (grouped is not null)
        {
            var narrow = context with { Limits = limits with { PrefillChunkTokens = 1 } };
            new FlowTransformer(narrow, config, config.Prefix).Apply(grouped, 0, config.NumSharedBlocks);
            error = Math.Max(error, (original - grouped).abs().max().item<float>());
        }
        if (!float.IsFinite(error) || error > 2e-5f) throw new InvalidDataException($"Flow head grouping error {error}.");
        Console.WriteLine($"PASS {config.NumSharedBlocks} interior layers, {config.NumHeads} heads, error {error:E4}.");
    }

    private static void CheckTransformLifetime(DirectoryInfo root, FlowConfiguration config)
    {
        using var scope = NewDisposeScope();
        using var matrix = new AdaptiveMatrix(8L << 20);
        using var weights = new ModelWeights(new SafeTensorArchive(root.FullName), default, matrix: matrix);
        using (var component = weights.Component(config.Prefix + "shared_blocks.0", sequential: true))
        {
            const int width = 384;
            var input = ones(width, width);
            var weight = component.Cached("probe", () => ones(width, width));
            component.Linear(input, weight).Dispose();
            component.Linear(input, weight).Dispose();
            // Make the timing decision deterministic. The selected path must still compare
            // its actual multiplication with a standard GEMM before retaining any views.
            var choice = matrix.Choices.Single();
            while (!choice.Decided) choice.Register(choice.AlternativeAt(0) ? 1 : 100);
            component.Linear(input, weight).Dispose();
            if (matrix.RetainedBytes != (long)width * width * sizeof(float))
                throw new InvalidDataException("A selected transform was not cached.");
        }
        if (matrix.RetainedBytes != 0) throw new InvalidDataException("A transform retained the previous component.");
        Console.WriteLine("PASS sequential component releases all transformed weights.");
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("Invalid flow input was accepted.");
    }

    private static void Profile(DirectoryInfo root, int threads, int tile)
    {
        if (tile < 1) throw new ArgumentOutOfRangeException(nameof(tile));
        var config = new FlowConfiguration(8192, 32, 5120, 1374, 1536, 24, 30, 1, 32, 32, 32, .0661, 1.6464, 0, true);
        var limits = new PipelineRuntimeLimits { PrefillChunkTokens = tile };
        var fixture = new FlowFixture(config);
        fixture.Write(root.FullName, 1);
        using var scope = NewDisposeScope();
        using var weights = new ModelWeights(new SafeTensorArchive(root.FullName), CancellationToken.None);
        var stage = Context(root.FullName, weights, limits);
        var layer = new FlowTransformer(stage, config, fixture.Prefix);
        using var random = new Generator(129, CPU);
        var state = randn(1, 9662, 1536, generator: random);
        var process = Process.GetCurrentProcess();
        long baseline = process.WorkingSet64;
        long allocated = GC.GetTotalAllocatedBytes();
        var busy = process.TotalProcessorTime;
        var time = Stopwatch.StartNew();
        layer.Apply(state, 0, 1);
        time.Stop();
        process.Refresh();
        var cpu = process.TotalProcessorTime - busy;
        long delta = GC.GetTotalAllocatedBytes() - allocated;
        if (!isfinite(state).all().item<bool>()) throw new InvalidDataException("Invalid synthetic layer output.");
        Console.WriteLine($"Flow synthetic block [9662,1536], {threads} threads, tile {tile}, " +
            $"{time.Elapsed.TotalSeconds:F3}s wall, {cpu.TotalSeconds:F3}s CPU, " +
            $"{baseline >> 20} MiB initial, {process.PeakWorkingSet64 >> 20} MiB peak, " +
            $"{process.PeakPagedMemorySize64 >> 20} MiB peak commit, {delta:N0} managed bytes.");
    }
}
