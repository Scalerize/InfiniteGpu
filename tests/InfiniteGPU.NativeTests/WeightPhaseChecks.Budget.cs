using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static partial class WeightPhaseChecks
{
    private static RepositoryFixture Snapshot(string path) => File.Exists(path)
        ? new RepositoryFixture(new RepositoryFixture.Snapshot(RepositoryFixture.Repository, RepositoryFixture.Revision,
            Path.GetDirectoryName(Path.GetFullPath(path))!, name => name == Path.GetFileName(path)))
        : new RepositoryFixture(path);

    internal static async Task BudgetAsync(string path, string? headers, CancellationToken ct)
    {
        DecoderConfig config;
        long vocabulary;
        bool nativeRows;
        if (headers == null)
        {
            using var hub = new HubClient(Snapshot(path));
            var revision = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
            config = revision.Config;
            vocabulary = revision.VocabularyBytes;
            nativeRows = revision.HasNativeRows;
        }
        else
        {
            var slices = MixedPrecisionChecks.Headers(path, headers);
            using var metadata = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(path, "config.json"), ct));
            var network = TensorSchema.Bind(metadata.RootElement, slices).Network;
            var text = network.Gated ?? throw new InvalidDataException("Expected a text tower.");
            config = DecoderConfig.FromGated(text.TextConfig, slices);
            nativeRows = true;
            var file = new FileInfo(Path.Combine(path, "tokenizer.json"));
            vocabulary = file.Exists ? file.Length : 0;
        }
        config.Validate();
        var shape = config.Shape;
        int context = Math.Min(128, shape.Context);
        var job = new Workload(context, Math.Min(16, context), SourceWeightBytes: config.SourceWeightBytes,
            ReturnToEmbedding: shape.Tied, InferenceOnly: true)
            { StreamWeights = true, PhaseWeights = true }.WithTokenizer(vocabulary, 16);
        job.Validate(shape);
        Console.WriteLine($"MODEL {config.ModelType} {shape.Layers} layers, {context} positions, " +
            $"tokenizer {vocabulary} B, {shape.Experts?.Count ?? 0} experts, {shape.Experts?.Selected ?? 0} active.");
        Ranges();
        if (nativeRows)
        {
            job = job with { SliceWeightRows = true };
            Ranges();
        }

        void Ranges()
        {
            Report(new(0, shape.Layers));
            if (shape.Layers < 2) return;
            int middle = shape.Layers / 2;
            Report(new(0, middle));
            Report(new(middle, shape.Layers - middle));
        }

        void Report(LayerRange layers)
        {
            var stage = new StageDefinition(config, job, layers);
            var min = WeightPhasePlan.Measure(shape, job, layers);
            long disk = PipelinePlanner.DiskBytes(shape, job, layers);
            long full = PipelinePlanner.StoredBytes(shape, job, layers);
            var plan = new WeightPhasePlan(stage, min.MinimumBytes);
            long reload = checked(plan.Groups.Sum(group => group.Sum(t => t.StorageBytes(config.SourceWeightBytes)))
                + plan.Intervals.Sum(t => t.Rows * t.Stride));
            var all = WeightLayout.ForStage(shape, layers, shape.Tied).ToArray();
            long bank = all.Where(t => t.Name.Contains(".experts.", StringComparison.Ordinal))
                .GroupBy(t => t.Name[..t.Name.IndexOf(".experts.", StringComparison.Ordinal)])
                .Select(g => g.Sum(t => t.StorageBytes(config.SourceWeightBytes))).DefaultIfEmpty().Max();
            var transfer = WeightPhasePlan.Reload(shape, job, layers, min.MinimumBytes);
            long omitted = plan.Intervals.Sum(t => (t.SourceRows - t.Rows) * t.Stride);
            if (plan.FixedBytes + plan.LargestBytes != min.MinimumBytes || plan.FixedBytes + reload + omitted != full ||
                omitted != transfer.OmittedBytes || reload != transfer.Bytes)
                throw new InvalidDataException("The budget disagrees with the archives.");
            string mode = job.SliceWeightRows ? "ROWS" : "RANGE";
            Console.WriteLine($"{mode} {layers.Start}..{layers.End} full={full} fixed={min.Fixed} " +
                $"matrix={min.Largest} bank={bank} minimum={min.MinimumBytes} disk={disk} " +
                $"ram={stage.PeakBytes} groups={plan.Count} reload={reload}");
        }
    }
}
