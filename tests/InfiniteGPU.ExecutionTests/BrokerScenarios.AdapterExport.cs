using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Azure.Storage;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Application;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private static byte[][] AdapterFiles(ClusterJob job, ref WorkerResult leader, ref WorkerResult peer)
    {
        var files = new byte[2][];
        for (int i = 0; i < files.Length; i++)
        {
            var layout = new AdapterCheckpoint(new(job.Model.Config, job.Workload, job.Layers[i]));
            var file = files[i] = layout.Allocate(out int offset);
            var factors = MemoryMarshal.Cast<byte, float>(file.AsSpan(offset));
            for (int j = 0; j < factors.Length; j++) factors[j] = i + (float)j / factors.Length;
            string hash = Convert.ToHexString(SHA256.HashData(file));
            // Mix an indexed checkpoint with one from an older worker using a whole-file digest.
            if (i == 0) leader = leader with { AdapterSha256 = hash, AdapterLayerHashes = layout.LayerHashes(file) };
            else peer = peer with { AdapterSha256 = hash };
        }
        return files;
    }

    private async Task VerifyAdapterExportAsync(LanguageStore store, Group group, ReservedMember[] members, byte[][] files)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Testing", Args = [], ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var paths = new string[files.Length];
        int reads = 0, redirected = 0, ranges = 0;
        bool redirect = false;
        app.MapGet("/forbidden", () => { Interlocked.Increment(ref redirected); return TypedResults.BadRequest(); });
        app.MapGet("/{**path}", IResult (HttpContext http) =>
        {
            Interlocked.Increment(ref reads);
            int index = Array.IndexOf(paths, http.Request.Path.Value);
            Require(index >= 0 && http.Request.Query["sp"] == "r" && http.Request.Query.ContainsKey("sig"));
            if (http.Request.Headers.ContainsKey("Range")) Interlocked.Increment(ref ranges);
            return redirect ? TypedResults.Redirect("/forbidden") : TypedResults.File(files[index], enableRangeProcessing: true);
        });
        await app.StartAsync(_ct);
        var job = group.Job;
        var endpoint = new Uri($"{app.Urls.Single()}/testaccount");
        Require(endpoint.IsLoopback);
        var key = new StorageSharedKeyCredential("testaccount", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        using var storage = new TaskArtifactStorage(new BlobServiceClient(endpoint, key),
            Options.Create(new AzureStorageOptions()), app.Environment);
        for (int i = 0; i < paths.Length; i++)
        {
            var lease = group.Leases[i];
            var address = new ArtifactAddress(job.TaskId, lease.SubtaskId, TaskUploadFileType.Output, "adapter", "safetensors");
            paths[i] = storage.Read(address, ApiOwner, lease.LeaseId).AbsolutePath;
        }
        var services = new ServiceCollection();
        services.AddSingleton(storage).AddScoped(_ => store).AddScoped<AdapterStorage>();
        AdapterExport.Register(services);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        var export = scope.ServiceProvider.GetRequiredService<AdapterExport>();
        var adapters = scope.ServiceProvider.GetRequiredService<AdapterStorage>();
        var shards = await store.CheckpointsAsync(job.TaskId, ApiOwner, _ct);
        VerifyTensorRestore(adapters, shards, members[0]);
        foreach (var member in members)
        {
            var resume = adapters.Resolve(member with { ResumeFromTaskId = job.TaskId }, shards);
            var part = resume.Parts.Single();
            var range = member.Assignment.Definition.Layers;
            Require(part.Start == range.Start && part.Count == range.Count &&
                new Uri(part.Url).AbsolutePath == paths[member.Assignment.Index]);
        }
        RejectReceipt(() => adapters.Resolve(ApiOwner, job.TaskId, shards[..1]));
        RejectReceipt(() => adapters.Resolve(ApiOwner, job.TaskId, [shards[1], shards[0]]));
        RejectReceipt(() => adapters.Resolve(ApiOwner, job.TaskId, [shards[0], shards[1] with { LeaseId = null }]));
        RejectReceipt(() => adapters.Resolve(ApiOwner, job.TaskId, [shards[0], shards[1] with { SubtaskId = Guid.NewGuid() }]));
        RejectReceipt(() => adapters.Resolve(ApiOwner, job.TaskId, [shards[0], shards[1] with { Results = "{}" }]));
        var expected = AdapterArchive.Select(new(job.Model.Config, job.Workload, new(0, job.Model.Config.NumHiddenLayers)), files);
        bool progressive = false;
        using var output = new ExportSink(expected, () => progressive |= reads == 1);
        await ThrowsAsync<KeyNotFoundException>(() => export.WriteAsync("foreign-owner", job.TaskId, output, _ct));
        Require(reads == 0 && output.Written == 0);
        database.Sql.Reset();
        await export.WriteAsync(ApiOwner, job.TaskId, output, _ct);
        Require(database.Sql.Statements.Length == 1 && reads == 2 && output.Written == expected.Length && progressive);
        await using var db = database.Open();
        var results = new TaskResultStore(db);
        var query = new TaskResultQuery(results);
        var download = new TaskResultDownload(results, export);
        database.Sql.Reset();
        Require(await query.ReadAsync(ApiOwner, job.TaskId, _ct) is
            [{ Name: "adapter", Format: "safetensors", Generated: true, FileUrl: null }]);
        Require(database.Sql.Statements.Length == 1 && reads == 2);
        using var stream = new ExportSink(expected);
        Require(!await download.WriteAsync("foreign-owner", job.TaskId, 0, stream, _ct));
        Require(!await download.WriteAsync(ApiOwner, job.TaskId, 1, stream, _ct) && reads == 2);
        database.Sql.Reset();
        Require(await download.WriteAsync(ApiOwner, job.TaskId, 0, stream, _ct));
        Require(database.Sql.Statements.Length == 2 && reads == 4 && stream.Written == expected.Length);
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        using var interrupted = new ExportSink(expected, abort.Cancel);
        await ThrowsAsync<OperationCanceledException>(() => export.WriteAsync(ApiOwner, job.TaskId, interrupted, abort.Token));
        Require(interrupted.Written > 0 && interrupted.Written < expected.Length && reads == 5);
        foreach (var file in files)
        {
            file[^1] ^= 1;
            using var broken = new ExportSink(expected);
            await ThrowsAsync<InvalidDataException>(() => export.WriteAsync(ApiOwner, job.TaskId, broken, _ct));
            Require(broken.Written < expected.Length);
            file[^1] ^= 1;
        }
        redirect = true;
        using var denied = new ExportSink(expected);
        await ThrowsAsync<InvalidDataException>(() => export.WriteAsync(ApiOwner, job.TaskId, denied, _ct));
        Require(redirected == 0 && denied.Written == 0 && ranges == 0);
        redirect = false;
        int before = reads;
        await VerifyInterleavedExportAsync(job, adapters.Resolve(ApiOwner, job.TaskId, shards).Source.Parts, files);
        Require(reads - before == 3 && ranges == 2);
        Console.WriteLine("PASS LoRA results list 1 SQL, download 2 SQL, 2 signed reads, streamed safetensors, cancellation, owner, digests and no redirects.");
    }

    private static void VerifyTensorRestore(AdapterStorage adapters, AdapterRow[] shards, ReservedMember member)
    {
        var saved = member.Assignment.Job;
        var m = saved.Model.Config.Shape;
        int split = m.Expansion / 2;
        var work = new Workload(64, 16, AdapterRank: saved.Workload.AdapterRank, InferenceOnly: true)
        {
            SpoolAdapter = AdapterStorage.NeedsSpool(shards)
        };
        var leader = new LayerRange(0, m.Layers) { Slice = new(0, 2, 0, m.Heads, 0, m.KeyValueHeads, 0, split) };
        var peer = new LayerRange(0, m.Layers) { Slice = new(1, 2, m.Heads, 0, m.KeyValueHeads, 0, split, m.Expansion - split) };
        var inference = new ClusterJob(Guid.NewGuid(), saved.Model, work, [leader, peer], 4, 0, 0, 0,
            saved.FrameLimit, Resume: true);
        inference.ValidatePurpose();
        Require(work.SpoolAdapter && !AdapterStorage.NeedsSpool(shards[..1]));
        var first = member.Assignment with { Job = inference };
        var second = first with { Index = 1, Prompt = null };
        var source = adapters.Resolve(ApiOwner, saved.TaskId, shards, first).Source;
        var empty = adapters.Resolve(ApiOwner, saved.TaskId, shards, second).Source;
        Require(source.Parts.Count == shards.Length && source.Version > 0 &&
            empty.Version == source.Version && empty.Parts.Count == 0);
        RejectReceipt(() => adapters.Resolve(ApiOwner, saved.TaskId,
            [shards[0], shards[1] with { Results = "{}" }], second));
        long spool = PipelinePlanner.AdapterSpoolBytes(m, work, leader);
        Require(spool >= new AdapterCheckpoint(first.Definition).Length &&
            PipelinePlanner.AdapterSpoolBytes(m, work, peer) == 0 &&
            PipelinePlanner.DiskBytes(m, work, leader) - PipelinePlanner.DiskBytes(m,
                work with { SpoolAdapter = false }, leader) == spool);
        var ready = new WorkerReady(PipelinePlanner.StoredBytes(m, work, peer), 0,
            WeightLayout.ForStage(m, peer, work.ReturnToEmbedding).Count(), 8L << 20, 1, empty.Version, 0);
        var follower = member with { Assignment = second };
        RunReports.CheckReady(follower, ready);
        RejectReceipt(() => RunReports.CheckReady(follower, ready with { InitialVersion = 0 }));
        Console.WriteLine("PASS tensor restore validates both archives, reserves temporary space and omits FFN-only grants.");
    }

    private async Task VerifyInterleavedExportAsync(ClusterJob job, IReadOnlyList<CheckpointPart> urls, byte[][] files)
    {
        // Ordinal names put 10 and 11 before 2. The legacy shard must resume from the next
        // unread byte after those indexed factors, preserving its digest across both ranges.
        var stage = new StageDefinition(job.Model.Config with { NumHiddenLayers = 12 },
            job.Workload with { AdapterRank = 128 }, new(0, 12));
        var expected = new AdapterCheckpoint(stage).Allocate(out int offset);
        var factors = MemoryMarshal.Cast<byte, float>(expected.AsSpan(offset));
        for (int i = 0; i < factors.Length; i++) factors[i] = i / 1024f;
        var parts = new CheckpointPart[2];
        for (int i = 0; i < parts.Length; i++)
        {
            var range = i == 0 ? new LayerRange(0, 10) : new LayerRange(10, 2);
            var subset = stage with { Layers = range };
            byte[] data = files[i] = AdapterArchive.Select(subset, [expected]);
            parts[i] = new(urls[i].Url, Convert.ToHexString(SHA256.HashData(data)), range.Start, range.Count)
            {
                LayerHashes = i == 0 ? null : new AdapterCheckpoint(subset).LayerHashes(data)
            };
        }
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        using var sink = new ExportSink(expected);
        await AdapterArchive.ExportToAsync(stage, parts, client, url => new Uri(url), sink, _ct);
        Require(sink.Written == expected.Length);
        Console.WriteLine($"PASS interleaved 12-layer LoRA export, {sink.Written} bytes, 2 ranges and 1 complete read.");
    }

    private sealed class ExportSink(byte[] expected, Action? onPayload = null) : Stream
    {
        private readonly long _header = 8 + System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(expected);
        internal int Written { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            Require(data.Span.SequenceEqual(expected.AsSpan(Written, data.Length)));
            Written += data.Length;
            if (Written > _header) onPayload?.Invoke();
            return ValueTask.CompletedTask;
        }
    }
}
