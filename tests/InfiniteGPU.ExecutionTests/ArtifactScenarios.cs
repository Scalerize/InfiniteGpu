using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Azure.Storage;
using Azure.Storage.Blobs;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.DispatchTests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using static InfiniteGPU.ExecutionTests.PlanScenarios;

namespace InfiniteGPU.ExecutionTests;

internal static class ArtifactScenarios
{
    private sealed class TestHost : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "StorageTest";
        public string ContentRootPath { get; set; } = string.Empty;
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    public static async Task RunAsync(TestDatabase database, string script)
    {
        var ct = database.Token;
        const string account = "devstoreaccount1";
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
        int port;
        using (var socket = new TcpListener(IPAddress.Loopback, 0))
        {
            socket.Start();
            port = ((IPEndPoint)socket.LocalEndpoint).Port;
        }
        var dir = Directory.CreateTempSubdirectory("InfiniteGpu-BlobTest-");
        var info = new ProcessStartInfo("node")
        {
            CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = dir.FullName,
            ArgumentList = { Path.GetFullPath(script), "--inMemoryPersistence", "--disableTelemetry", "--silent",
                "--skipApiVersionCheck", "--blobHost", "127.0.0.1", "--blobPort", port.ToString() }
        };
        info.Environment["AZURITE_ACCOUNTS"] = $"{account}:{key}";
        using var emulator = Present(Process.Start(info));
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            while (!emulator.HasExited)
            {
                using var client = new TcpClient();
                try { await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token); break; }
                catch (SocketException) { await Task.Delay(100, timeout.Token); }
            }
            Require(!emulator.HasExited);
            var service = new BlobServiceClient(new Uri($"http://127.0.0.1:{port}/{account}"),
                new StorageSharedKeyCredential(account, key), new BlobClientOptions { Retry = { MaxRetries = 0 } });
            using var storage = new TaskArtifactStorage(service, Microsoft.Extensions.Options.Options.Create(new AzureStorageOptions()),
                new TestHost());
            await using var db = database.Open();
            var urls = new TaskUploadUrlService(storage, db, database.Clock);
            using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
            var job = Guid.NewGuid();
            var step = Guid.NewGuid();
            async Task<TaskUploadUrlResult> Write(string actor, TaskUploadFileType type, string name, string ext, byte value)
            {
                var slot = await urls.GenerateUploadUrlAsync(actor, job, step, type, name, ext, ct);
                Require(ArtifactReference.TryParse(slot.BlobUri, out var address) && address.InputName == name);
                Require(!slot.BlobUri.Contains("sig=") && !slot.BlobUri.Contains(key));
                using var upload = new HttpRequestMessage(HttpMethod.Put, slot.UploadUri);
                upload.Headers.Add("x-ms-blob-type", "BlockBlob");
                upload.Content = new ByteArrayContent([value, 1, 2]);
                using var response = await http.SendAsync(upload, ct);
                Require(response.IsSuccessStatusCode, $"Blob creation failed {response.StatusCode}");
                return slot;
            }
            async Task Read(string actor, string uri, byte expected)
            {
                Require(ArtifactReference.TryParse(uri, out var file));
                database.Sql.Reset();
                var signed = await urls.GenerateReadUrlAsync(actor, job, step, file.FileType, file.InputName, file.FileExtension, ct);
                Require(signed.IsLoopback && database.Sql.Statements.Length == 1);
                var actual = await http.GetByteArrayAsync(signed, ct);
                Require(actual.SequenceEqual(new byte[] { expected, 1, 2 }));
            }
            var model = await Write(Owner, TaskUploadFileType.Model, "model", "onnx", 1);
            var optimizer = await Write(Owner, TaskUploadFileType.Model, "optimizer", "onnx", 2);
            var checkpoint = await Write(Owner, TaskUploadFileType.Model, "checkpoint", "ckpt", 3);
            var eval = await Write(Owner, TaskUploadFileType.Model, "eval", "onnx", 4);
            var a = await Write(Owner, TaskUploadFileType.Input, "layer/a", "npy", 5);
            var b = await Write(Owner, TaskUploadFileType.Input, "layer:a", "npy", 6);
            var other = await Write(Provider, TaskUploadFileType.Model, "model", "onnx", 7);
            Require(other.UploadUri != model.UploadUri && other.BlobUri == model.BlobUri);
            using (var overwrite = new HttpRequestMessage(HttpMethod.Put, model.UploadUri))
            {
                overwrite.Headers.Add("x-ms-blob-type", "BlockBlob");
                overwrite.Content = new ByteArrayContent([99]);
                using var response = await http.SendAsync(overwrite, ct);
                Require(!response.IsSuccessStatusCode, "An upload ticket must not allow overwrites.");
            }
            var estimator = new TaskResourceEstimator(storage);
            var sources = new[] { model, optimizer, checkpoint, eval, a, b };
            var requirements = await estimator.EstimateAsync(Owner, TaskType.Train, sources.Select(x => x.BlobUri), null, ct);
            Require(requirements.DiskBytes == GiB + 18);
            await ThrowsAsync<ArgumentException>(() => estimator.EstimateAsync(Owner, TaskType.Inference,
                ["https://unrelated.invalid/model"], null, ct));

            var task = new Entity.Task
            {
                Id = job, UserId = Owner, Type = TaskType.Inference, Name = "Private", OnnxModelBlobUri = model.BlobUri,
                RequiredRamBytes = GiB, CreatedAt = database.Clock.GetUtcNow().UtcDateTime
            };
            var work = new Subtask
            {
                Id = step, Task = task, TaskId = job, RequiredRamBytes = GiB, RequiredDiskBytes = GiB,
                OnnxModelBlobUri = model.BlobUri, ExecutionSpecJson = """{"runMode":"inference"}""",
                Params = JsonSerializer.Serialize(new { inference = new { bindings = new[] { new { fileUrl = a.BlobUri } } } })
            };
            db.Subtasks.Add(work);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            for (int i = 0; i < sources.Length; i++) await Read(Owner, sources[i].BlobUri, (byte)(i + 1));
            await ThrowsAsync<UnauthorizedAccessException>(() => Read(Provider, model.BlobUri, 1));
            await ThrowsAsync<UnauthorizedAccessException>(() => Write(Owner, TaskUploadFileType.Input, "new", "npy", 9));
            await ThrowsAsync<UnauthorizedAccessException>(() => Write(Provider, TaskUploadFileType.Output, "result", "npy", 8));
            var worker = Present(await database.Registry(db).JoinAsync(Provider, "blob-worker", "blob-connection",
                new HardwareCapabilitiesDto { ProtocolVersion = 2, ExecutionProvider = "cpu", CpuEstimatedTops = 5,
                    TotalRamBytes = 16 * GiB, AvailableRamBytes = 12 * GiB, MaxConcurrentTasks = 1,
                    TotalDiskBytes = 32 * GiB, AvailableDiskBytes = 16 * GiB, NetworkDownloadMbps = 50, NetworkUploadMbps = 8 }, ct));
            var dispatcher = database.Service(db);
            var assigned = Present(await dispatcher.AcceptSubtaskAsync(step, Provider, worker.Id, ct));
            await Read(Provider, model.BlobUri, 1);
            await Read(Provider, a.BlobUri, 5);
            await ThrowsAsync<UnauthorizedAccessException>(() => Read(Provider, b.BlobUri, 6));
            var result = await Write(Provider, TaskUploadFileType.Output, "result", "npy", 8);
            var lease = new WorkerLease(step, assigned.LeaseId, worker.Id, Provider, worker.ConnectionId);
            Present(await dispatcher.CompleteSubtaskAsync(lease, new SubmitResultDto
            {
                LeaseId = assigned.LeaseId, SubtaskId = step, CompletedAtUtc = database.Clock.GetUtcNow(),
                Metrics = new ExecutionMetricsDto { Device = "cpu", MemoryGBytes = 1, DurationSeconds = 0 },
                Outputs = new[] { new { tensorName = "result", payloadType = "Binary", fileUrl = result.BlobUri, format = "npy" } }
            }, ct));
            await Read(Owner, result.BlobUri, 8);
            await ThrowsAsync<UnauthorizedAccessException>(() => Read(Provider, a.BlobUri, 5));
            await ThrowsAsync<UnauthorizedAccessException>(() => Write(Provider, TaskUploadFileType.Output, "late", "npy", 9));
            Console.WriteLine("PASS isolated Azurite. Four model slots, disjoint owner and tensor paths, immutable uploads, " +
                "lease-scoped reads, signed links, one SQL command per artifact.");
        }
        finally
        {
            if (!emulator.HasExited) emulator.Kill(entireProcessTree: true);
            await emulator.WaitForExitAsync(CancellationToken.None);
            if (!dir.EnumerateFileSystemInfos().Any()) dir.Delete();
        }
    }
}
