using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.DispatchTests;
using InfiniteGPU.Desktop.Services;
using Microsoft.AspNetCore.SignalR.Client;

namespace InfiniteGPU.ClusterTests;

/// <summary>Exercise production HTTP readers, cache keys, Kestrel, SQL, desktop leases and native
/// AppContainers without a Hub account. Only the repository's HTTP responses are simulated.</summary>
internal sealed class TensorClusterFixture : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("InfiniteGPU-TensorCluster-");
    private readonly AppDbContext _db;
    private readonly TensorCheckpoint _checkpoint;
    private ClusterJob _job = null!;
    internal string Cache { get; }
    internal long ModelBytes => _checkpoint.ModelBytes;
    internal byte[] BaseFingerprint()
    {
        using var source = File.OpenRead(Path.Combine(_checkpoint.Directory, "model.safetensors"));
        return System.Security.Cryptography.SHA256.HashData(source);
    }
    internal long AssignedBytes { get; private set; }
    internal long Downloaded { get; private set; }
    internal long ExportBytes { get; private set; }
    internal int RestoredCopies { get; private set; }
    internal int Checkpoints { get; private set; }
    internal TestClock QuoteClock { get; } = new();

    internal TensorClusterFixture(AppDbContext db, int heads)
    {
        _db = db;
        _checkpoint = new(2, heads);
        Cache = _root.CreateSubdirectory("providers").FullName;
    }

    internal HubClient Open() => new(new RepositoryFixture(_checkpoint.Directory));

    internal async Task PrepareAsync(LanguageTaskRequest request,
        List<(string User, ExecutionRequestedDto Grant)> workers, long quota, CancellationToken ct)
    {
        // The isolated worker has no mock network configuration. Prime exactly its assigned
        // immutable ranges via the standard cache API before starting each real process.
        _job = await TensorCheckpoint.AssignmentAsync(_db, request.TaskId, ct);
        var model = _job.Model.Config.Shape;
        var work = _job.Workload;
        if (_job.Layers.Length != workers.Count || _job.TensorParallel != (workers.Count > model.Layers) ||
            _job.Resume != request.ResumeFromTaskId.HasValue)
            throw new InvalidDataException("A forced tensor plan was not assigned.");
        if (_job.Resume) RestoredCopies += _job.TensorParallel ? _job.Layers.Count(l => l.Slice!.Heads > 0) : 1;
        AssignedBytes = Downloaded = 0;
        using var hub = Open();
        foreach (var (provider, grant) in workers)
        {
            var stage = grant.Subtask.ExecutionSpec!.Language!;
            var definition = new StageDefinition(_job.Model.Config, work, _job.Layers[stage.Index]);
            if (definition.Layers.Slice is { } slice)
            {
                var expected = new LanguageTensorDto(slice.FirstHead, slice.Heads, slice.FirstKeyValueHead,
                    slice.KeyValueHeads, slice.FirstNeuron, slice.Neurons, slice.FirstToken, slice.TokenCount,
                    HardwareCapabilitiesDto.ProfileProtocol,
                    GradientReduction: work.Training ? "sum" : null);
                if (stage.Tensor != expected) throw new InvalidDataException("Missing tensor protocol or placement.");
            }
            if (TensorTraining.OwnsCheckpoint(definition))
            {
                Checkpoints++;
                ExportBytes += new AdapterCheckpoint(definition).Length;
            }
            using var cache = new TensorCache(Path.Combine(Cache, provider), quota);
            var manifest = await cache.ManifestAsync(hub, _job.Model, definition, ct);
            if (definition.First) await cache.FetchTokenizerAsync(hub, _job.Model, ct);
            var transfer = await cache.FetchAsync(hub, manifest, stage.PeakBytes, ct);
            if (transfer.AssignedBytes != PipelinePlanner.StoredBytes(model, work, definition.Layers) ||
                _job.TensorParallel && transfer.AssignedBytes >= ModelBytes)
                throw new InvalidDataException("The private checkpoint size differs from the native reservation.");
            AssignedBytes += transfer.AssignedBytes;
            Downloaded += transfer.DownloadedBytes;
        }
        Console.WriteLine($"Prepared {workers.Count} private assignments. {AssignedBytes} bytes, {Downloaded} new.");
    }

    internal async Task VerifyAsync(LanguageTaskRequest request, SubtaskDto[] stages, LanguageNodeReceipt[] receipts,
        bool direct, bool retried, CancellationToken ct)
    {
        if (receipts.Any(r => r.Transferred != 0 || !direct && r.DirectLinks != 0))
            throw new InvalidDataException("Unexpected network source or peer transport.");
        int completed = await TensorCheckpoint.ReleasedLeases(_db, request.TaskId, ct);
        if (completed != stages.Length * (retried ? 2 : 1))
            throw new InvalidDataException("Unreleased or duplicate worker lease.");
        var reports = stages.OrderBy(s => s.ExecutionSpec!.Language!.Index).Select(s => JsonSerializer.Deserialize<JsonElement>(
            s.OutputArtifacts.Single(a => a.TensorName == "stage").Payload!)).ToArray();
        int version = reports[0].GetProperty("version").GetInt32();
        if (reports.Any(r => r.GetProperty("version").GetInt32() != version) ||
            (version > 0) != (_job.Resume || _job.Workload.Training))
            throw new InvalidDataException("Worker adapter versions diverged.");
        if (_job.Workload.Training)
        {
            foreach (var member in stages)
            {
                int rank = member.ExecutionSpec!.Language!.Index;
                bool owner = TensorTraining.OwnsCheckpoint(_job.Workload, _job.Layers[rank]);
                if (member.OutputArtifacts.Count(a => a.TensorName == "adapter") != (owner ? 1 : 0))
                    throw new InvalidDataException("Invalid checkpoint ownership.");
                if (_job.Layers[rank].Slice is not { } slice) continue;
                var expected = TensorTraining.Calls(_job.Model.Config.Shape, _job.Workload, slice,
                    request.Epochs, request.Epochs);
                if (reports[rank].GetProperty("calls").GetInt32() != expected ||
                    reports[rank].GetProperty("tokenCount").GetInt32() != request.Epochs * 6)
                    throw new InvalidDataException("Invalid packed update counters.");
            }
            return;
        }
        var usage = reports[0].GetProperty("usage");
        var prompts = usage.GetProperty("promptTokensBySequence").Deserialize<int[]>()!;
        var generated = usage.GetProperty("generatedTokens").Deserialize<int[]>()!;
        int chunk = _job.Workload.ChunkTokens;
        int chunks = prompts.Sum(n => (n + chunk - 1) / chunk) + generated.Sum() - generated.Length;
        int positions = prompts.Sum() + generated.Sum() - generated.Length;
        if (!prompts.SequenceEqual([5, 3]) || !generated.SequenceEqual([4, 4]) || receipts.Any(r => r.Positions != positions))
            throw new InvalidDataException("Incorrect position or sequence accounting.");
        for (int i = 0; i < reports.Length; ++i)
        {
            var part = _job.Layers[i];
            int calls = part.Slice == null ? chunks : i == 0 ? chunks * (2 + 2 * part.Count)
                : chunks * part.Count * (part.Slice.Heads == 0 ? 1 : 2) + (part.Slice.TokenCount > 0 ? generated.Sum() : 0);
            if (reports[i].GetProperty("calls").GetInt32() != calls + prompts.Length ||
                reports[i].GetProperty("tokenCount").GetInt32() != positions)
                throw new InvalidDataException("A physical tensor phase changed the logical usage counters.");
        }
    }

    public void Dispose()
    {
        _checkpoint.Dispose();
        _root.Delete(true);
    }
}

internal sealed partial class ClusterScenario
{
    private async Task RejectTensorGroupAsync(List<(string User, ExecutionRequestedDto Grant)> workers)
    {
        var (provider, failed) = workers.Single(w => w.Grant.Subtask.ExecutionSpec!.Language!.Index == 1);
        await _hubs[provider].InvokeAsync("FailedResult", new FailedResultDto
        {
            SubtaskId = failed.Subtask.Id, LeaseId = failed.LeaseId, FailedAtUtc = DateTimeOffset.UtcNow
        }, ct);
        // A cooperative retry replaces the entire set, including the leader. A delayed
        // ticket request from the previous group must not open the replacement room.
        foreach (var (user, grant) in workers)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/tasks/language/lease");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identity.Issue(Account(user)));
            request.Content = JsonContent.Create(new LanguageTicketRequest(grant.Subtask.Id, grant.LeaseId));
            using var response = await _http.SendAsync(request, ct);
            Check(response.StatusCode == HttpStatusCode.Forbidden, "revoked tensor lease cannot rejoin");
        }
    }

    private async Task TensorAsync(TensorClusterFixture model)
    {
        var frozen = model.BaseFingerprint();
        var request = new LanguageTaskRequest
        {
            TaskId = Guid.NewGuid(), Model = RepositoryFixture.Repository, Revision = RepositoryFixture.Revision,
            Name = "Local tensor integration", Precision = "float32", WorkerCount = 1, MaxNewTokens = 4,
            ContextTokens = 128, JsonLines = true, Prompt = "\"v1 v9 v4 v21 v5\"\n\"v27 v44 v12\""
        };
        var baseline = await ExecuteAsync(request);
        Check(JsonSerializer.Deserialize<string[]>(baseline.Text!) is { Length: 2 } outputs &&
            outputs.All(s => !string.IsNullOrEmpty(s)), "nonempty single-worker result");
        foreach (var (count, warm, retry) in new[] { (4, false, false), (4, true, false), (3, false, true) })
        {
            var result = await ExecuteAsync(request with { TaskId = Guid.NewGuid(), WorkerCount = count }, retry);
            Check(result.Text == baseline.Text, "native tensor predictions in original prompt order");
            if (warm) Check(model.Downloaded == 0, "reuse the exact worker ranges on replay");
        }
        Console.WriteLine("PASS 1 → 4 → 4 → 3 native workers, identical predictions, warm cache, retry and released SQL leases.");
        var training = request with
        {
            Type = TaskType.Train, TaskId = Guid.NewGuid(), WorkerCount = 2,
            AdapterRank = 4, Epochs = 4, LearningRate = .3, SequencesPerStep = 2
        };
        var single = await ExecuteAsync(training with { TaskId = Guid.NewGuid(), WorkerCount = 1 });
        var checkpoint = await ExecuteAsync(training);
        Check(checkpoint.Version == 4 && checkpoint.Loss > 0 && checkpoint.Loss < checkpoint.FirstLoss, "four complete adapter updates");
        var inference = request with
        {
            TaskId = Guid.NewGuid(), AdapterRank = training.AdapterRank, ResumeFromTaskId = checkpoint.Id
        };
        var adapted = await ExecuteAsync(inference);
        var restored = await ExecuteAsync(inference with { TaskId = Guid.NewGuid(), WorkerCount = 4 });
        Check(adapted.Text != null && adapted.Text != baseline.Text && restored.Text == adapted.Text &&
            adapted.Version == checkpoint.Version &&
            restored.Version == checkpoint.Version, "repartitioned read-only adapter predictions");
        Check(!_grants.Reader.TryPeek(out _), "no duplicate assignment after idempotent submissions");
        Console.WriteLine("PASS 2 training stages, same restored adapter version and predictions on 1 and 4 workers.");
        var sharded = await ExecuteAsync(training with { TaskId = Guid.NewGuid(), WorkerCount = 4 });
        await CompareAdaptersAsync(checkpoint, 4, single, sharded);
        var resumed = await ExecuteAsync(training with
        {
            TaskId = Guid.NewGuid(), WorkerCount = 3, ResumeFromTaskId = sharded.Id
        }, failFollower: true);
        var continued = await ExecuteAsync(training with
        {
            TaskId = Guid.NewGuid(), WorkerCount = 2, ResumeFromTaskId = checkpoint.Id
        });
        await CompareAdaptersAsync(continued, 8, resumed);
        var serial = await ExecuteAsync(inference with { TaskId = Guid.NewGuid(), ResumeFromTaskId = resumed.Id });
        var parallel = await ExecuteAsync(inference with
        {
            TaskId = Guid.NewGuid(), ResumeFromTaskId = continued.Id, WorkerCount = 4
        });
        Check(serial.Text == parallel.Text && serial.Version == 8 && parallel.Version == 8,
            "restore tensor training on a single worker and whole-layer training across four workers");
        Check(!_grants.Reader.TryPeek(out _), "all tensor training grants consumed");
        Check(frozen.AsSpan().SequenceEqual(model.BaseFingerprint()), "frozen decoder base SHA-256");
        Console.WriteLine("PASS LoRA frozen base SHA-256 unchanged, checkpoint repartitioned from 4 to 3 ranks.");
        Console.WriteLine($"PASS LoRA {target} same factors on 1, 2 and 4 workers, unchanged after rank retry at resume.");
    }

    private sealed record AdapterResult(string Name, string Format, string? FileUrl, string? Sha256, long? Bytes,
        bool Generated);

    private async Task CompareAdaptersAsync(Output reference, int version, params Output[] attempts)
    {
        // Read each adapter exactly once. The host checks the total against all exported factors.
        var expected = await ExportAsync(reference);
        int offset = checked(8 + (int)BinaryPrimitives.ReadInt64LittleEndian(expected));
        foreach (var actual in attempts)
        {
            Check(reference.Version == version && actual.Version == version &&
                Math.Abs(reference.Loss!.Value - actual.Loss!.Value) <= 1e-5, "tensor update and resumed loss");
            var file = await ExportAsync(actual);
            Check(file.Length == expected.Length && file.AsSpan(0, offset).SequenceEqual(expected.AsSpan(0, offset)),
                "canonical adapter names and dimensions");
            var original = MemoryMarshal.Cast<byte, float>(expected.AsSpan(offset));
            var candidate = MemoryMarshal.Cast<byte, float>(file.AsSpan(offset));
            float error = 0;
            for (int i = 0; i < original.Length; i++)
                error = Math.Max(error, Math.Abs(original[i] - candidate[i]));
            Check(original.Length == 2 * 4 * (64 + 64 + 64 + 32) && error <= 1e-5f, "all exported adapter factors");
            Console.WriteLine($"PASS tensor update {version}, loss {actual.Loss:G8}, {original.Length} factors, max error {error:E3}.");
        }

        async Task<byte[]> ExportAsync(Output output)
        {
            string path = $"/api/tasks/{output.Id:D}/results";
            var results = await ApiAsync<AdapterResult[]>(path, null);
            if (results is not [{ Name: "adapter", Format: "safetensors" } result])
                throw new InvalidDataException("Expected a single adapter result.");
            // Only partitioned adapters require assembly. A complete checkpoint is a signed storage read.
            if (output.SingleRank is { } rank)
            {
                if (result.Generated || result.FileUrl is not { } file ||
                    !ArtifactReference.IsFor(file, output.Id, rank, TaskUploadFileType.Output, "adapter", "safetensors"))
                    throw new InvalidDataException("Invalid single-rank checkpoint reference.");
                var reader = new ArtifactClient(_http, new ExecutionSettings
                {
                    TransferSeconds = 20, LocalStoragePort = address.Port, MaxArtifactMiB = 1
                });
                var bytes = await reader.DownloadModelAsync(file, identity.Issue(_owner), ct);
                Check(bytes.Length == result.Bytes && Convert.ToHexString(SHA256.HashData(bytes))
                    .Equals(result.Sha256, StringComparison.OrdinalIgnoreCase), "single-rank adapter size and digest");
                return bytes;
            }
            Check(result.Generated && result.FileUrl == null, "distributed adapter assembled on demand");
            using var request = new HttpRequestMessage(HttpMethod.Get, path + "/0");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", identity.Issue(_owner));
            using var response = await _http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync(ct);
        }
    }
}
