using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

internal static partial class MediaPromptChecks
{
    /// <summary>Replay encoder IGPA files through independent decoder shards.
    /// Compare the result to the original end-to-end worker, without a decoder cut.</summary>
    internal static async Task ConditionalAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var source, var fixture, var language, var count, var chunk, var capacities, .. var options])
            throw new ArgumentException("Expected model, final acoustic fixture, language (- for auto), tokens, chunk, worker MiB, [--stream] [--joined] [--page rows].");
        set_num_threads(1);
        using var hub = new HubClient(new RepositoryFixture(source));
        var revision = await hub.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct);
        var config = revision.Config;
        var archive = new SafeTensorArchive(source);
        var cross = config.CrossAttention ?? throw new InvalidDataException("A conditional decoder was expected.");
        var local = DecoderConfig.Read(source, archive: archive);
        var serialized = JsonSerializer.Deserialize<DecoderConfig>(JsonSerializer.Serialize(config))!;
        serialized.Validate();
        if (serialized.Shape != config.Shape || config.Shape != local.Shape)
            throw new InvalidDataException("The Hub, serialized and local conditional descriptions differ.");
        int rowsArg = Array.IndexOf(options, "--rows");
        if (rowsArg >= 0)
        {
            int rowLimit = int.Parse(options[rowsArg + 1]);
            if (!cross.VariableRows || rowLimit > cross.SourceRows) throw new InvalidDataException("Invalid encoder row limit.");
            cross = cross with { SourceRows = rowLimit };
            config = config with { CrossAttention = cross };
            revision = revision with { Config = config };
        }
        string? selected = language == "-" ? null : language;
        var prefix = config.Generation!.SpeechPrefix(0, config.VocabSize, config.MaxPositionEmbeddings, selected);
        int limit = int.Parse(count);
        int tile = int.Parse(chunk);
        var offers = LocalOffers(capacities);
        bool auto = selected == null;
        Console.WriteLine($"conditional decoder {config.NumHiddenLayers} layers, {cross.SourceRows}x{config.HiddenSize} " +
            $"input rows, prefix {string.Join(',', prefix.Select(t => t?.ToString() ?? "?"))}, " +
            $"calls {cross.PrefixCalls(tile, !auto)}, projections {cross.PrefixProjections(!auto)}");
        if (fixture == "-") return;
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Conditional-");
        try
        {
            string root = temp.FullName;
            File.Copy(Path.Combine(source, "tokenizer.json"), Path.Combine(root, "tokenizer.json"));
            var input = await PrepareConditionalFilesAsync(root, fixture, options.Contains("--joined"), ct);
            var prompt = MediaPrompt.Create(MediaLayout.ForCrossAttention(config), selected, input);
            long bytes = input.Sum(f => f.Bytes);
            var layout = cross.Layout(bytes, input.Length, config.HiddenSize);
            int windows = layout.Windows;
            int[]? rows = cross.VariableRows
                ? Enumerable.Range(0, windows).Select(i => layout.Rows(i, cross.SourceRows)).ToArray() : null;
            int page = Array.IndexOf(options, "--page");
            int context = Math.Min(config.MaxPositionEmbeddings, checked(prefix.Length + limit - 1));
            var workload = new Workload(context, Math.Min(tile, context), InferenceOnly: true,
                WeightBytes: config.Dtype == "bfloat16" ? 2 : 4, Frames: limit,
                ReturnToEmbedding: config.Shape.Tied && !options.Contains("--return-last"),
                SourceWeightBytes: config.SourceWeightBytes)
            {
                StreamWeights = options.Contains("--stream"), LeaderMediaFileBytes = bytes,
                AttentionPageTokens = page < 0 ? 0 : int.Parse(options[page + 1])
            }.WithTokenizer(revision.VocabularyBytes, 16);
            var plan = PipelinePlanner.Plan(config.Shape, workload, offers, offers.Length);
            var ranges = plan.Stages.Select(p => p.Layers).ToArray();
            Console.WriteLine($"  {windows} windows / {input.Length} parts / {bytes} B / chunk {workload.ChunkTokens}, " +
                $"source wire {(ranges.Length - 1L) * (rows?.Sum() ?? windows * cross.SourceRows) * config.HiddenSize * workload.WeightBytes} B");
            var baseline = await RunAsync([new(0, config.NumHiddenLayers)], workload with
                { AttentionPageTokens = 0, StreamWeights = false });
            var split = await RunAsync(ranges, workload);
            if (baseline.Length != split.Length) throw new InvalidDataException("Incomplete conditional result.");
            double error = 0;
            for (int i = 0; i < baseline.Length; ++i) error = Math.Max(error, Difference(baseline[i], split[i]));
            if (!(error <= 1e-3)) throw new InvalidDataException($"Conditional score difference {error}.");
            Console.WriteLine($"PASS {windows} windows x {ranges.Length} stages, {split.Length} matching tokens, peak score error {error:E3}.");

            async Task<BatchToken[]> RunAsync(LayerRange[] layers, Workload job)
            {
                var leader = new StageDefinition(config, job, layers[0]);
                using var tokenizer = new EncoderPromptTokenizer(root, leader, [MediaInput.Describe(leader, prompt)]);
                var ids = tokenizer.Encode(prompt.Text);
                if (!ids.SequenceEqual(prefix.Select(id => id ?? -1))) throw new InvalidDataException("Inconsistent prefix.");
                var stages = new List<IDecoderStage>();
                try
                {
                    var metrics = new List<ConditionalCounter>();
                    var used = new HashSet<string>();
                    foreach (var range in layers)
                    {
                        var definition = leader with { Layers = range };
                        if (layers.Length > 1 && definition.PeakBytes > offers.Max(o => o.MemoryBytes))
                            throw new InvalidDataException("Conditional placement exceeded the available memory.");
                        var slices = await LocalWeightsAsync(hub, revision, archive, definition,
                            job.ReturnToEmbedding ? used : [], ct);
                        long stored = PipelinePlanner.StoredBytes(config.Shape, job, range);
                        if (slices.Values.Sum(s => s.Length) != stored)
                            throw new InvalidDataException("Wrong decoder storage reservation.");
                        var stage = new DecoderStage(definition, new Union(slices), definition.PeakBytes, scratchDirectory: root);
                        var counter = new ConditionalCounter(stage, rows);
                        stages.Add(counter);
                        metrics.Add(counter);
                        if (definition.First) tokenizer.Attach(stage);
                    }
                    await using var pipeline = new DecoderPipeline(stages);
                    stages.Clear();
                    var result = new List<BatchToken>();
                    var texts = new List<string>();
                    var combined = cross.VariableRows ? new List<int>() : null;
                    var timer = Stopwatch.StartNew();
                    for (int window = 0; window < windows; window++)
                    {
                        int budget = combined == null ? limit : SourceLayout.OutputTokens(limit - combined.Count, windows - window);
                        var output = new CompletionText(budget, null, tokenizer.Decode);
                        await foreach (var item in pipeline.GenerateConditionedAsync(ids, budget, ct, rows?[window]))
                        {
                            bool end = output.Append(item.Id, config.IsEnd(item.Id));
                            if (!end) combined?.Add(item.Id);
                            bool final = end || output.Count == budget;
                            result.Add(new(window, output.Count - 1, item, final));
                        }
                        texts.Add(output.Text.Trim());
                    }
                    timer.Stop();
                    var sourcePlan = SourceTransfer.For(cross, job.ChunkTokens, windows, auto ? 0 : windows, rows);
                    foreach (var stage in metrics)
                        if (stage.SourceCalls != sourcePlan.Calls || stage.SourceRows != sourcePlan.Positions ||
                            stage.Prefills != windows * cross.PrefixCalls(job.ChunkTokens, !auto) + result.Count - windows ||
                            stage.Released != windows)
                            throw new InvalidDataException("Conditional RPC accounting mismatch.");
                    string text = combined == null ? string.Join(' ', texts).Trim() :
                        combined.Count == 0 ? "" : tokenizer.Decode(combined).Trim();
                    Console.WriteLine($"  {layers.Length} stages, {timer.Elapsed.TotalSeconds:F3}s, " +
                        $"process peak {Process.GetCurrentProcess().PeakWorkingSet64 >> 20} MiB, {result.Count} decoded tokens, " +
                        $"{text.Length} chars, {sourcePlan.Calls} source RPCs per stage.");
                    if (!options.Contains("--prefix-only"))
                    {
                        using var expected = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(fixture, "expected.json"), ct));
                        if (expected.RootElement.GetProperty("text").GetString() != text)
                            throw new InvalidDataException("Conditional decoding changed the original transcript.");
                    }
                    return result.ToArray();
                }
                finally { foreach (var stage in stages) await stage.DisposeAsync(); }
            }
        }
        finally { temp.Delete(true); }
    }

    private static async Task<MediaFile[]> PrepareConditionalFilesAsync(string directory, string fixture, bool join,
        CancellationToken ct)
    {
        var inputs = Directory.EnumerateFiles(fixture, "input*.activation")
            .OrderBy(x => Path.GetFileName(x).Split('.') is [_, var index, _] ? int.Parse(index) : 0).ToArray();
        if (inputs.Length == 0) throw new InvalidDataException("Missing encoder activations.");
        var files = new List<MediaFile>();
        for (int part = 0; part < (join ? 1 : inputs.Length); part++)
        {
            string name = MediaInput.FileName(0, part);
            await using var target = File.Create(Path.Combine(directory, name));
            for (int i = part; i < (join ? inputs.Length : part + 1); ++i)
            {
                await using var stream = File.OpenRead(inputs[i]);
                if (i != part) stream.Position = 9;
                await stream.CopyToAsync(target, ct);
            }
            target.Position = 0;
            files.Add(new(name, target.Length, Convert.ToHexString(await SHA256.HashDataAsync(target, ct))));
        }
        return files.ToArray();
    }

    private sealed class ConditionalCounter(DecoderStage stage, int[]? rows) : IDecoderStage
    {
        public StageDefinition Definition => stage.Definition;
        internal long SourceCalls, SourceRows, Prefills, Released;
        public ValueTask<DecoderReply> RunAsync(DecoderRequest request, CancellationToken ct)
        {
            switch (request.Op)
            {
                case DecoderOp.Source:
                    SourceCalls++;
                    int count = rows?[Released] ?? Definition.Config.CrossAttention!.SourceRows;
                    SourceRows += Math.Min(Definition.Workload.ChunkTokens, count - request.Position);
                    break;
                case DecoderOp.Decode: Prefills++; break;
                case DecoderOp.Release: Released++; break;
            }
            return stage.RunAsync(request, ct);
        }
        public ValueTask DisposeAsync() => stage.DisposeAsync();
    }
}
