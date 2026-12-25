using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;

internal static partial class TransferAudit
{
    internal static async Task VerifySequenceAsync(string source, string[] options, CancellationToken ct)
    {
        if (options.Length > 1 || options is [var output] && Directory.Exists(output))
            throw new ArgumentException("Expected a sequence checkpoint and optional new directory.");
        TorchSharp.torch.set_num_threads(1);
        var target = options.Length == 0 ? Directory.CreateTempSubdirectory("InfiniteGPU-SequenceRoutes-") :
            Directory.CreateDirectory(options[0]);
        try
        {
            var observer = new Observer($"/{RepositoryFixture.Repository}/resolve/{RepositoryFixture.Revision}/",
                new RepositoryFixture(source));
            using var hub = new HubClient(observer);
            var policy = new HubReadPolicy();
            var original = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
                RepositoryFixture.Revision, ct, policy), policy, ct);
            var files = original.Files.Where(HubClient.IsCheckpointSource).ToDictionary(f => f.Name);
            var all = original.Index!.Select(t => t with { File = files[t.File].Remote }).ToArray();
            long headers = observer.Validate(all, [], files.Values);
            VerifySequenceRoles(source, original.Network!, all);
            Console.WriteLine($"PASS sequence table roles, {all.Length} tensors, {headers} header bytes.");
            foreach (string task in new[] { "feature-extraction", "sentence-similarity" })
            {
                if (!original.Supports(task)) continue;
                await Encode(task, target.CreateSubdirectory(task));
            }

            async Task Encode(string task, DirectoryInfo directory)
            {
                string Local(string part) => directory.CreateSubdirectory(part).FullName;
                var bundle = original.ForTask(task, 1);
                AssignmentChecks.Verify(original, task, bundle);
                var network = bundle.Network!;
                if (network.SequenceTables is not { EncoderOnly: true } || network.Blocks != network.Layers + 1 ||
                    original.ForCatalog().ForTask(task, 1).Network != network || network != bundle.Layout?.Network)
                    throw new InvalidDataException("A feature path retained the decoder.");
                var limits = new PipelineRuntimeLimits { MaxEmbeddingTokens = 9, PrefillChunkTokens = 3 };
                var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], 1,
                    PipelineBundle.Runtime, limits);
                var inputs = new Dictionary<string, JsonElement>
                {
                    ["text"] = JsonSerializer.SerializeToElement("Des nuages blancs passent dans le ciel au-dessus de Paris.")
                };
                if (task == "sentence-similarity")
                    inputs.Add("other", JsonSerializer.SerializeToElement("White clouds float above a city in France."));
                var baseline = PipelineRunner.RunModel(Local("baseline"), source, new(job, inputs), limits, 1, ct);
                const long mib = 1 << 20;
                PipelineDevice Device(int i) => new(new(i, 0, 0, new byte[8]), 400 * mib, 4L << 30, 10, 100, 1, false);
                var workspace = PipelinePlanner.EstimateWorkspace(bundle.Layout, limits.MaxEmbeddingTokens, 1, 1, 0);
                workspace[0] += 16L * original.VocabularyBytes;
                workspace[^1] += 16L * original.VocabularyBytes;
                var planner = new DevicePlanner(bundle.Layout, 256 * mib, workspace, [Device(1), Device(2)], 0, 0);
                int count = Math.Min(3, network.Blocks);
                var plan = planner.PlanWithStreaming(0, count, count, 1);
                var stages = plan.Select(p => new PipelineStage(p.Stage.Range.Start, p.Stage.Range.Count,
                    p.Stage.MemoryBytes, p.Stage.DownloadBytes) { StreamFromBytes = p.StreamFromBytes }).ToArray();
                var chain = new OfflineStageChain(job, inputs, stages, 2, 1, options.Length > 0, Local, _ => { })
                    { MaximumConcurrentBranches = 1 };
                long traffic = 0;
                var visited = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < stages.Length; i++)
                {
                    var range = plan[i].Stage.Range;
                    string folder = Local($"weights-stage-{i}");
                    var selected = all.Where(t => network.Includes(t.Name, range)).ToArray();
                    foreach (var t in selected)
                    {
                        if (t.Name.Contains("decoder.", StringComparison.Ordinal) || t.Name == "lm_head.weight" ||
                            !visited.Add(t.Name) && !t.Name.EndsWith(".relative_attention_bias.weight", StringComparison.Ordinal))
                            throw new InvalidDataException($"Redundant weight {t.Name}.");
                    }
                    await hub.MaterializeAsync(bundle, range, policy, folder, ct);
                    var archive = new SafeTensorArchive(folder);
                    VerifyArchive(archive, selected, source);
                    if (File.Exists(Path.Combine(folder, "generation_config.json")))
                        throw new InvalidDataException("An embedding stage requested generation settings.");
                    traffic += observer.Validate(all, selected, files.Values);
                    var reply = chain.Run(i, folder, true, ct, archive: archive);
                    if (i != stages.Length - 1) continue;
                    if (baseline.Json is not { } expected || reply.Json is not { } actual ||
                        baseline.InputUnits != reply.InputUnits || !JsonElement.DeepEquals(expected, actual))
                        throw new InvalidDataException("The split changed the encoder output.");
                }
                Console.WriteLine($"PASS {task}, {visited.Count}/{all.Length} distinct tensors, " +
                    $"{traffic} HTTP weight bytes, {stages.Length} stages, {chain.Branches} branches, " +
                    $"{chain.ActivationBytes} B IGPA, {baseline.Seconds:F3}s vs {chain.Seconds:F3}s, identical JSON.");
            }
        }
        finally { if (options.Length == 0) target.Delete(true); }
    }

    private static void VerifySequenceRoles(string source, PipelineNetwork model, WeightSlice[] index)
    {
        var tables = model.SequenceTables ?? throw new InvalidDataException("Not a sequence model.");
        if (tables.EncoderOnly || model.SequenceClassifier != null || !tables.EncoderShared || !tables.DecoderShared)
            throw new InvalidDataException("Expected a checkpoint with one shared vocabulary.");
        var description = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(source, "config.json")));
        string prefix = tables.Prefix;
        var shared = index.Single(t => t.Name == prefix + "shared.weight");
        foreach (bool encoder in new[] { false, true })
        foreach (bool decoder in new[] { false, true })
        {
            var tensors = new List<WeightSlice>(index);
            if (encoder) tensors.Add(shared with { Name = prefix + "encoder.embed_tokens.weight" });
            if (decoder) tensors.Add(shared with { Name = prefix + "decoder.embed_tokens.weight" });
            var network = TensorSchema.Bind(description, tensors).Network;
            bool First(string name) => network.Includes(name, new(0, 1));
            bool Last(string name) => network.Includes(name, new(network.Blocks - 1, 1));
            if (First(shared.Name) == encoder || Last(shared.Name) == decoder ||
                network.Includes(shared.Name, new(1, network.Layers)))
                throw new InvalidDataException("The shared vocabulary followed an explicit lookup.");
            if (tables.Relative)
            {
                string bias = prefix + "encoder.block.0.layer.0.SelfAttention.relative_attention_bias.weight";
                if (First(bias) || Last(bias) || !network.Includes(bias, new(1, 1)))
                    throw new InvalidDataException("An encoder bias reached an unrelated endpoint.");
                if (network.Includes(prefix + "decoder.block.0.layer.1.EncDecAttention.relative_attention_bias.weight",
                    new(0, network.Blocks))) throw new InvalidDataException("An unused cross-attention bias was selected.");
            }
        }
        if (!tables.Relative) return;
        var only = index.Where(t => t.Name.StartsWith(prefix + "encoder.", StringComparison.Ordinal) ||
            t.Name == shared.Name).ToArray();
        var reduced = TensorSchema.Bind(description, only);
        if (reduced.Network.SequenceTables?.EncoderOnly != true || reduced.Program.Supports("text2text-generation"))
            throw new InvalidDataException("A standalone encoder requires a decoder.");
    }
}
