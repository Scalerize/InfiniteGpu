using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Pipelines;
using InfiniteGPU.Pipelines.Runtime;
using SkiaSharp;
using static TorchSharp.torch;

internal static partial class TransferAudit
{
    internal static async Task VerifyContrastiveAsync(string[] args, CancellationToken ct)
    {
        long initial = Tensor.TotalCount;
        if (args is [var snapshot, "features" or "labels", var destination, var threadsText])
        {
            if (Directory.Exists(destination)) throw new InvalidOperationException("Choose a new test directory.");
            int threads = int.Parse(threadsText);
            if (threads < 1) throw new ArgumentOutOfRangeException(nameof(args));
            set_num_threads(threads);
            await ContrastiveAsync(snapshot, Directory.CreateDirectory(destination), args[1] == "features", true, true, threads, ct);
        }
        else if (args.Length == 0)
        {
            set_num_threads(1);
            var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Visual-");
            try
            {
                foreach (var (video, sigmoid, packed, tokenizer) in new[]
                {
                    (false, false, false, true), (true, false, false, true), (false, true, false, true),
                    (false, false, true, true), (true, false, true, false)
                })
                {
                    var path = temp.CreateSubdirectory(Guid.NewGuid().ToString("N"));
                    string source = path.CreateSubdirectory("source").FullName;
                    new ImageClassificationFixture().Contrastive(source, video, sigmoid, packed, tokenizer);
                    await ContrastiveAsync(source, path.CreateSubdirectory("features"), true, tokenizer, false, 1, ct);
                    if (tokenizer) await ContrastiveAsync(source, path.CreateSubdirectory("labels"), false, true, false, 1, ct);
                }
            }
            finally { temp.Delete(true); }
        }
        else throw new ArgumentException("Expected contrastive-vision [snapshot features|labels new_directory threads].");
        if (Tensor.TotalCount != initial) throw new InvalidDataException("A visual projection retained tensors.");
    }

    private static async Task ContrastiveAsync(string source, DirectoryInfo path, bool features, bool tokenizer,
        bool export, int threads, CancellationToken ct)
    {
        const long mib = 1 << 20;
        var observer = new Observer($"/{RepositoryFixture.Repository}/resolve/{RepositoryFixture.Revision}/",
            new RepositoryFixture(source));
        using var hub = new HubClient(observer);
        var policy = new HubReadPolicy();
        var original = await hub.MeasureAsync(await hub.InspectAsync(RepositoryFixture.Repository,
            RepositoryFixture.Revision, ct, policy), policy, ct);
        var shape = original.Network?.Contrastive ?? throw new InvalidDataException("Missing dual encoder shape.");
        string task = features ? shape.FeatureTask : shape.LabelTask;
        var bundle = original.ForTask(task, 1);
        var layout = bundle.Layout!;
        var network = layout.Network;
        var selected = network.Contrastive!;
        if (!original.Supports(task) || original.Supports(shape.LabelTask) != tokenizer || selected.FeaturesOnly != features ||
            features && network.Blocks != shape.Vision.Layers + 2 || original.ForCatalog().ForTask(task, 1).Network != network ||
            network.UsesTokenizer(new(0, network.Blocks)) == features)
            throw new InvalidDataException("Unexpected contrastive route or tokenizer ownership.");
        var files = bundle.Files.Where(HubClient.IsCheckpointSource).ToDictionary(f => f.Name);
        var index = bundle.Index!.Select(t => t with { File = files[t.File].Remote }).ToArray();
        long headers = observer.Validate(index, [], files.Values);
        var tensors = index.Where(t => network.Includes(t.Name, new(0, network.Blocks))).ToArray();
        if (features && tensors.Any(t => t.Name.StartsWith("text", StringComparison.Ordinal) ||
            t.Name.StartsWith("prompt", StringComparison.Ordinal) || t.Name.StartsWith("logit", StringComparison.Ordinal)))
            throw new InvalidDataException("A visual projection included text or prompt weights.");
        string[] labels = features ? [] : ["red circle", "green square", "a small dot"];
        var inputs = new Dictionary<string, JsonElement>();
        if (!features) inputs.Add("labels", JsonSerializer.SerializeToElement(labels));
        byte[] binary = shape.Video ? VideoFixture.Bytes() : Picture();
        var limits = new PipelineRuntimeLimits { InputPixels = VideoFixture.Side * VideoFixture.Side,
            PrefillChunkTokens = export ? 256 : 2 };
        long[] Workspace(int tile)
        {
            long[] bytes = selected.Workspace(tile, labels.Length, binary.Length, limits.SourcePixels);
            if (selected.Video) bytes[0] += 384 * mib;
            if (!features) bytes[shape.Bridge] += 16L * bundle.VocabularyBytes;
            return bytes;
        }
        PipelineDevice Device(int id, int capacity) => new(new(id, 0, 0, new byte[8]), capacity * mib, 4L << 30,
            10, 100, 1, false);
        var planner = new DevicePlanner(layout, 256 * mib, Workspace(limits.PrefillChunkTokens),
            [Device(1, 768), Device(2, 752)], 0, binary.Length);
        int requested = export ? 3 : network.Blocks;
        var partition = planner.PlanWithTiles(0, requested, requested, 1, new(network.Positions, 1,
            limits.PrefillChunkTokens), Workspace, i => selected.TransferBytes(i, labels.Length));
        var stages = partition.Stages.Select(p => new PipelineStage(p.Stage.Range.Start, p.Stage.Range.Count,
            p.Stage.MemoryBytes, p.Stage.DownloadBytes) { StreamFromBytes = p.StreamFromBytes }).ToArray();
        var job = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, [], [], 1,
            PipelineBundle.Runtime, limits with { PrefillChunkTokens = partition.PrefillChunkTokens });
        string Local(string part) => path.CreateSubdirectory(part).FullName;
        void Input(string root) => File.WriteAllBytes(Path.Combine(root, shape.Video ? "input.video" : "input.image"), binary);
        string whole = Local("whole");
        Input(whole);
        var reference = PipelineRunner.RunModel(whole, source, new(job, inputs), job.Limits!, threads, ct);
        var chain = new OfflineStageChain(job, inputs, stages, 1, threads, export, Local, Input);
        long traffic = 0;
        var pending = tensors.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        for (int i = 0; i < stages.Length; i++)
        {
            var range = partition.Stages[i].Stage.Range;
            string folder = Local($"weights-stage-{i}");
            var assigned = tensors.Where(t => network.Includes(t.Name, range)).ToArray();
            if (assigned.Any(t => !pending.Remove(t.Name))) throw new InvalidDataException("Repeated projection weights.");
            await hub.MaterializeAsync(bundle, range, policy, folder, ct);
            if (File.Exists(Path.Combine(folder, "tokenizer.json")) != network.UsesTokenizer(range) &&
                File.Exists(Path.Combine(source, "tokenizer.json"))) throw new InvalidDataException("Wrong tokenizer assignment.");
            var archive = new SafeTensorArchive(folder);
            VerifyArchive(archive, assigned, source);
            traffic += observer.Validate(index, assigned, files.Values);
            long previous = chain.ActivationBytes;
            var reply = chain.Run(i, folder, export, ct, archive: archive);
            long transfer = chain.ActivationBytes - previous;
            if (transfer > selected.TransferBytes(range.End - 1, labels.Length) ||
                range.End <= shape.Bridge && transfer != selected.TransferBytes(range.End - 1, labels.Length))
                throw new InvalidDataException("Unexpected projection activation volume.");
            if (i + 1 != stages.Length) continue;
            if (pending.Count != 0) throw new InvalidDataException("Missing projection weights.");
            double error = SimilarityError(reference, reply, features, features ? shape.Projection : labels.Length);
            Console.WriteLine($"PASS {task}, {tensors.Length}/{index.Length} tensors, {tensors.Sum(t => t.Length)}/" +
                $"{index.Sum(t => t.Length)} B weights, {headers} B inspection, {traffic} HTTP weight-file B, " +
                $"{stages.Length} stages, {chain.ActivationBytes} B IGPA, {reference.Seconds:F3}s vs {chain.Seconds:F3}s, " +
                $"max error {error:E4}.");
        }
        if (!export)
        {
            RejectVisualFrame(path, job, stages, inputs, ct);
            if (!features) await ValidateBridgeAsync(hub, original, path, source, observer, ct);
        }
    }

    private static byte[] Picture()
    {
        using var bitmap = new SKBitmap(19, 13);
        bitmap.Erase(SKColors.Crimson);
        using var stream = new MemoryStream();
        bitmap.Encode(stream, SKEncodedImageFormat.Png, 100);
        return stream.ToArray();
    }

    private static double SimilarityError(PipelineReply reference, PipelineReply split, bool features, int size)
    {
        if (reference.Json is not { } expected || split.Json is not { } actual ||
            expected.GetArrayLength() != size || actual.GetArrayLength() != size)
            throw new InvalidDataException("Invalid prediction shape.");
        double error = 0;
        for (int i = 0; i < size; i++)
        {
            if (!features && expected[i].GetProperty("label").GetString() != actual[i].GetProperty("label").GetString())
                throw new InvalidDataException("Changed label order.");
            double a = features ? expected[i].GetDouble() : expected[i].GetProperty("score").GetDouble();
            double b = features ? actual[i].GetDouble() : actual[i].GetProperty("score").GetDouble();
            error = Math.Max(error, Math.Abs(a - b));
        }
        return double.IsFinite(error) && error <= 1e-5 ? error :
            throw new InvalidDataException($"Projection error {error:E4}.");
    }
}
