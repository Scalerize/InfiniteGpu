using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PartitionTests;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Exercise the shipping two-process import and exactly the same cache key on submission.
/// Public repositories and precomputed PyTorch values are replaced by local test data.</summary>
internal static class CaptureTrainingCheck
{
    internal static async Task<int> RunAsync(string directory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        directory = Path.GetFullPath(directory);
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        var ct = limit.Token;
        const int fileLimit = FrozenFixture.Limit;
        using var fixture = await FrozenFixture.OpenAsync(directory, ct);
        var (request, expected) = await ReadRequestAsync(fixture, ct);
        string user = Guid.NewGuid().ToString("N");
        int requests = 0;
        using var hub = FrozenFixture.CreateHub(directory, handler => new Counter(handler, () => Interlocked.Increment(ref requests)));
        var clock = Stopwatch.StartNew();
        var material = await TrainingMaterial.ReadAsync(hub, null, request, fileLimit, ct);
        var runtime = AppContainerWorker.CaptureDigest;
        if (material.Frozen == null || material.Frozen.Snapshot.Fingerprint() != fixture.Snapshot.Fingerprint())
            throw new InvalidDataException("A verified, metadata-only base is required.");
        string key = TrainingDraft.CacheKey(material, request.TaskId, user, runtime);
        int headers = requests;
        var draft = await TrainingDraft.CreateAsync(key, material, request, hub, fileLimit, ct);
        draft.CheckLimits(request, material, fileLimit);
        long cold = clock.ElapsedMilliseconds;
        var proof = CaptureManifest.Verify(draft.Manifest, draft.Program);
        var data = fixture.Data;
        if (draft.Plan.Weights is not { Captured: true } weights || weights.Digest != proof.Graph.Sha256 ||
            weights.Revision != fixture.Package.Revision || weights.Repository != fixture.Package.Repository ||
            weights.WeightBytes != fixture.Package.WeightBytes || draft.Plan.Loss != data.Loss ||
            draft.Objective.Kind != expected.Kind || draft.Objective.Output != expected.Output ||
            draft.Objective.Target != expected.Target ||
            !draft.Objective.Parameters.ToHashSet(StringComparer.Ordinal).SetEquals(fixture.Selection.Parameters.Select(p => p.Parameter)) ||
            proof.TrainingArtifacts?.Frozen?.TrainableSha256 !=
                CaptureManifest.Verify(data.ManifestBytes, data.Graph).TrainingArtifacts!.Frozen!.TrainableSha256 ||
            requests <= headers)
            throw new InvalidDataException("The locally captured training program differs from the reference.");
        _ = await PinnedOnnxPackage.PrepareAsync(hub, weights, draft.Program, ct);

        var submit = request with { Hub = material.Hub, SubtaskId = Guid.NewGuid(), SourceSha256 = material.Digest,
            Objective = draft.Objective, ApprovedProgram = null };
        int before = requests;
        clock.Restart();
        var selection = await TrainingMaterial.ReadAsync(hub, null, submit, fileLimit, ct);
        draft.CheckLimits(submit, selection, fileLimit);
        if (key != TrainingDraft.CacheKey(selection, submit.TaskId, user, runtime) || requests != before ||
            key == TrainingDraft.CacheKey(selection, submit.TaskId, user + "other", runtime) ||
            key == TrainingDraft.CacheKey(selection, submit.TaskId, user, runtime + "other") ||
            key == TrainingDraft.CacheKey(selection, Guid.NewGuid(), user, runtime))
            throw new InvalidDataException("Invalid capture reuse.");
        long warm = clock.ElapsedMilliseconds;
        var changed = await TrainingMaterial.ReadAsync(hub, null, submit with { SourceSha256 = new('1', 64) }, fileLimit, ct);
        if (key == TrainingDraft.CacheKey(changed, submit.TaskId, user, runtime)) throw new InvalidDataException();
        try
        {
            await changed.MaterializeAsync(hub, fileLimit, ct);
            throw new InvalidOperationException("Stale training must require a new review.");
        }
        catch (InvalidDataException) { }
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            sample = data.Name, headers, requests, cold, warm, weights.WeightBytes, weights.GraphBytes,
            trainable = draft.Objective.Parameters, draft.Plan.CheckpointBytes, draft.Plan.Loss
        }));
        return 0;
    }

    private static async Task<(TrainingImport Request, TrainingObjective Expected)> ReadRequestAsync(
        FrozenFixture fixture, CancellationToken ct)
    {
        var root = JsonNode.Parse(File.ReadAllBytes(Path.Combine(fixture.Root, "request.json")))!.AsObject();
        var training = root["training"]!;
        var source = root["source"]!;
        root.Remove("source");
        root.Remove("training");
        string[] parameters = training["parameters"]?.Deserialize<string[]>() ?? [];
        var goal = training["objective"] is { } objective
            ? new TrainingObjective((string)objective["kind"]!, (string)objective["output"]!,
                (string)objective["target"]!, parameters)
            : new TrainingObjective("loss", (string)training["loss"]!, null, parameters);
        var adapter = source["adapters"]?[0];
        string? task = (string?)source["task"];
        if (task == "auto") task = null;
        var basis = fixture.Package.Repository;
        if ((string?)source["kind"] == "module")
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            var files = new[] { "model.py", "request.json" }.Select(name => Path.Combine(fixture.Root, "author", name)).ToArray();
            var reviewed = await LocalModuleBundle.ReadAsync(files, false, CaptureFiles.ReadAsync, ct, prepareTraining: true);
            var checkpoint = new ModuleCheckpoint(basis, "state.safetensors", fixture.Package.Revision);
            return (new TrainingImport(Guid.NewGuid(), null, 16, false, new("loss", "loss", null, []), null,
                Partition: true, MaxExternalModelGiB: 1, Checkpoint: checkpoint) { ApprovedProgram = reviewed, Local = true }, goal);
        }
        var model = source["component"] is { } component ? basis + "/" + (string)component! : basis;
        var hub = new HubTrainingSource(adapter == null ? model : FrozenFixture.Adapter,
            (string)(adapter?["revision"] ?? source["revision"])!, task,
            task == null ? null : CaptureManifest.Verify(fixture.Data.ManifestBytes, fixture.Data.Graph).Source.ClassName,
            (string)training["frozen"]!["selection"]!, adapter == null ? null : basis + "@" + fixture.Package.Revision,
            (double?)adapter?["scale"] ?? 1, root.ContainsKey("inputs") ? root.ToJsonString() : null);
        return (new(Guid.NewGuid(), null, 16, false, goal, null, Partition: true, Hub: hub, MaxExternalModelGiB: 1), goal);
    }

    private sealed class Counter(HttpMessageHandler inner, Action count) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            count();
            return base.SendAsync(request, token);
        }
    }
}
