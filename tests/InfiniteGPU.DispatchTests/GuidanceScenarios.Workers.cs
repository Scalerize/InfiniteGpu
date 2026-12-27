#if DISPATCH_REAL_PIPELINES
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // Run after generating the independent random WAN test directory with
    // DenoisingChecks.Reference.py. The fixture handler cannot reach a real Hub.
    [SupportedOSPlatform("windows")]
    internal async Task GuidanceWorkersAsync(string directory)
    {
        Require(AppContainerWorker.PipelinesAvailable && !File.Exists(CaptureImage.Package(AppContext.BaseDirectory)));
        RequireNativeWorkerEnvironment();
        var source = Path.Combine(directory, "source");
        var files = new DirectoryInfo(source).EnumerateFiles("*", SearchOption.AllDirectories).Take(65).ToArray();
        Require(files.Length is > 0 and <= 64 && files.All(f => (f.Attributes & FileAttributes.ReparsePoint) == 0) &&
            files.Sum(f => f.Length) < 64L << 20);
        using var hub = new HubClient(new RepositoryFixture(source));
        var catalog = (await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, _ct)).ForCatalog();
        Require(catalog.RequiresComponentRuntime && catalog.CheckpointHeaders() is { Count: > 0 });
        await SeedAsync();
        var scratch = Directory.CreateTempSubdirectory("InfiniteGPU.TestGuidance.");
        try
        {
            foreach (bool image in new[] { false, true })
            {
                var run = new IsolatedGuidance(directory, scratch.FullName, image, catalog);
                await GuidanceHandoffAsync(run);
                run.Verify();
            }
        }
        finally { scratch.Delete(recursive: true); }
    }

    private static bool IsPythonAsset(string name) =>
        name.Contains("python", StringComparison.OrdinalIgnoreCase) ||
        Path.GetExtension(name).ToLowerInvariant() is ".py" or ".pyc" or ".pyd" or ".pyw";

    [SupportedOSPlatform("windows")]
    private static void RequireNativeWorkerEnvironment()
    {
        string language = Path.Combine(AppContext.BaseDirectory, "Language");
        Require(!new DirectoryInfo(language).EnumerateFiles("*", SearchOption.AllDirectories)
            .Any(file => IsPythonAsset(file.Name)));
        var info = new ProcessStartInfo(Path.Combine(language, "InfiniteGPU.Node.exe")) { UseShellExecute = false };
        // Prove sender settings are scrubbed even when its own PC hosts a worker.
        foreach (var key in new[] { "PYTHONHOME", "PYTHONPATH", "PATH", "VIRTUAL_ENV" })
            info.Environment[key] = "sender-only";
        WorkerEnvironment.Configure(info, training: false);
        Require(!info.Environment.Keys.Any(k => k.StartsWith("PYTHON", StringComparison.OrdinalIgnoreCase) ||
            k is "PATH" or "VIRTUAL_ENV"));
        Console.WriteLine("PASS compute package without the capture component and no inherited Python environment.");
    }

    [SupportedOSPlatform("windows")]
    private sealed class IsolatedGuidance : IGuidanceWorkload
    {
        private const int FileLimit = 8 << 20;
        private const long CacheLimit = 128L << 20;
        private readonly string _source;
        private readonly string _cache;
        private readonly bool _image;
        private readonly PipelineBundle _catalog;
        private readonly ConcurrentDictionary<int, int> _processes = new();
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private byte[]? _activation;
        private int _predictions;
        private int _hits;
        private int _verifiedProcesses;
        private int _moduleChecks;
        private float _max;
        private int _videoBytes;
        public PipelineParameters Program { get; }

        internal IsolatedGuidance(string directory, string cache, bool image, PipelineBundle catalog)
        {
            _source = directory;
            _cache = cache;
            _image = image;
            var task = image ? "image-to-video" : "text-to-video";
            var bundle = _catalog = catalog.ForTask(task, 32);
            var layout = Present(bundle.Layout);
            var geometry = Present(layout.Diffusion);
            var path = Present(geometry.Denoising);
            Require(path.Denoise == path.LastDenoise && path.Blocks == layout.Blocks.Length);
            var limits = new PipelineRuntimeLimits
            {
                MaxActivationMiB = 8, MaxOutputMiB = 8, DiffusionSteps = 5, DiffusionSeed = 42,
                DiffusionVideoWidth = 64, DiffusionVideoHeight = 32, DiffusionVideoFrames = 9,
                DiffusionTextLength = 12, DiffusionFramesPerSecond = 8, PrefillChunkTokens = 3,
                DiffusionGuidance = 5, PinnedComponents = new(bundle.ComponentPins, StringComparer.Ordinal)
            };
            var size = new RenderExtent(64, 32, 9, 12, image);
            var profile = Present(geometry.PairedGuidance(size, path.Denoise, limits.DiffusionSteps,
                limits.DiffusionGuidance, new PipelineRuntimeLimits().DiffusionGuidance));
            PipelineStage Stage(int first, int end)
            {
                long bytes = checked(layout.MetadataBytes + layout.Shared.Transfer +
                    layout.Blocks[first..end].Sum(b => b.Transfer) - layout.Duplicate(first, end).Transfer);
                Require(bytes > 0 && bytes < CacheLimit);
                return new(first, end - first, GiB, bytes) { StreamFromBytes = 1 };
            }

            var stages = new PipelinePartition([
                Stage(0, path.Denoise),
                Stage(path.Denoise, path.Denoise + 1) with { Guidance = profile with { Required = true } },
                Stage(path.Denoise + 1, path.Blocks)
            ]);
            var fields = new List<ModelField> { new("prompt", "text") };
            var inputs = new Dictionary<string, JsonElement> { ["prompt"] = JsonSerializer.SerializeToElement("v1  v4 &amp;#118;8") };
            if (image)
            {
                fields.Add(new("image", "image", "png", MaxBytes: FileLimit));
                inputs["image"] = JsonSerializer.SerializeToElement(true);
            }
            var spec = new PipelineJob(bundle.Repository, bundle.Revision, task, bundle.Bytes, fields.ToArray(),
                [new("video", "binary", "mp4", MaxBytes: FileLimit)], 32, bundle.RequiredRuntime, limits)
                { ExtendedStreaming = true, ComponentPins = bundle.ComponentPins };
            Program = new(spec, inputs, stages);
        }

        public async Task<SubmitResultDto> RunAsync(ExecutionRequestedDto dto, PipelineParameters job, int device,
            GuidanceSession? session, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var partition = Present(job.Partition);
            var spec = job.Pipeline;
            var limits = Present(spec.Limits);
            var stage = partition.Stages[partition.Index];
            Require(device is 0 or 1 && dto.Subtask.ResourceRequirements?.RamBytes == GiB &&
                spec.Model == _catalog.Repository && spec.Revision == _catalog.Revision &&
                stage == Program.Partition!.Stages[partition.Index] && (session != null) == (stage.Guidance != null));
            bool negative = job.GuidanceSeat is { Negative: true };
            using var hub = new HubClient(new RepositoryFixture(Path.Combine(_source, "source")));
            var headers = _catalog.CheckpointHeaders();
            var replay = ComponentSelection.Replay(new(PinnedComponents: limits.PinnedComponents),
                spec.ComponentPins, spec.Adapter, headers);
            var local = (await hub.InspectAsync(spec.Model, spec.Revision, ct, replay))
                .ForAssignment(spec.Pipeline, spec.MaxNewTokens, partition.ValidateStages());
            ComponentSelection.Check(spec.ComponentPins, local.ComponentPins, spec.Adapter, local.Adapter);
            GuidanceSession.VerifyStage(local, stage, spec.Pipeline, limits);
            var range = new LayerRange(stage.First, stage.Count);
            var cache = Directory.CreateDirectory(Path.Combine(_cache, $"pc-{device}")).FullName;
            var staging = Directory.CreateDirectory(Path.Combine(_cache, $"fill-{dto.Subtask.Id:N}")).FullName;
            long downloaded = await TensorCache.StagePipelineAsync(cache, CacheLimit, local, range,
                staging, token => hub.MaterializeAsync(local, range, replay, staging, token), ct);
            Require(downloaded >= 0 && downloaded < CacheLimit);

            using var worker = AppContainerWorker.StartPipeline(GiB);
            using var stop = ct.Register(worker.Stop);
            var errors = worker.Error.CopyToAsync(Stream.Null, ct);
            string root = worker.TempDirectory;
            string target = Directory.CreateDirectory(Path.Combine(root, "model")).FullName;
            Require(await TensorCache.StagePipelineAsync(cache, CacheLimit, local, range, target,
                _ => throw new InvalidDataException("A verified stage was unexpectedly refetched."), ct) == 0);
            Interlocked.Increment(ref _hits);
            var archive = new SafeTensorArchive(target);
            Require(archive.Tensors.All(t => local.Network!.Includes(t.Name, range)));
            if (partition.Index == 0 && _image)
                File.Copy(Path.Combine(_source, "input.png"), Path.Combine(root, "input.image"));
            else if (partition.Input is { } input)
            {
                var activation = Present(_activation);
                Require(!negative && activation.Length == input.Bytes && Digest(activation) == input.Sha256);
                await File.WriteAllBytesAsync(Path.Combine(root, "input.activation"), activation, ct);
            }
            if (session != null)
            {
                Require(_processes.TryAdd(device, worker.Process.Id));
                if (Interlocked.Increment(ref _predictions) == 2) _ready.TrySetResult();
                await _ready.Task.WaitAsync(ct);
                Require(_processes.Values.Distinct().Count() == 2);
            }

            Require(!new DirectoryInfo(worker.ImageDirectory).EnumerateFiles().Any(file => IsPythonAsset(file.Name)));
            await ObserveStartupAsync(worker.Process, ct);
            long start = Stopwatch.GetTimestamp();
            var execution = PipelineWorkerChannel.RunAsync(worker.Input, worker.Output,
                job with { Pipeline = spec with { CheckpointHeaders = headers } }, 1, JsonSerializerOptions.Web, session, ct);
            while (!execution.IsCompleted)
            {
                if (await Task.WhenAny(execution, Task.Delay(200, ct)) == execution) break;
                ct.ThrowIfCancellationRequested();
                if (worker.Process.HasExited) break;
                _ = CheckModules(worker.Process);
            }
            using var response = await execution;
            await worker.Process.WaitForExitAsync(ct);
            await errors;
            var result = response.RootElement;
            Require(worker.Process.ExitCode == 0 && result.GetProperty("ok").GetBoolean());
            var duration = result.GetProperty("seconds").GetDouble();
            long memory = worker.PeakBytes;
            Require(duration > 0 && duration <= Stopwatch.GetElapsedTime(start).TotalSeconds && memory is > 0 and <= GiB);
            var metrics = new ExecutionMetricsDto
            {
                Device = "cpu", ComputeSeconds = duration, DurationSeconds = duration,
                WorkingBytes = memory, MemoryGBytes = memory / (double)GiB,
                OutputUnits = result.TryGetProperty("outputUnits", out var frames) ? frames.GetInt32() : 0
            };
            string file = Path.Combine(root, "result.bin");
            object? outputs = null;
            if (negative)
                Require(result.GetProperty("format").GetString() == "guidance" && !File.Exists(file) &&
                    !File.Exists(Path.Combine(root, "input.activation")) && !File.Exists(Path.Combine(root, "input.image")));
            else
            {
                bool terminal = partition.Index == partition.Stages.Length - 1;
                string format = terminal ? "mp4" : "igpa";
                string name = terminal ? "video" : "activation";
                Require(result.GetProperty("format").GetString() == format && new FileInfo(file).Length is > 0 and <= FileLimit);
                var data = await File.ReadAllBytesAsync(file, ct);
                if (terminal)
                {
                    Require(data.AsSpan(4, 4).SequenceEqual("ftyp"u8) && metrics.OutputUnits == limits.DiffusionVideoFrames);
                    _videoBytes = data.Length;
                }
                else
                {
                    if (session != null) CompareLatent(data);
                    _activation = data;
                }
                outputs = new[] { new
                {
                    tensorName = name, payloadType = "Binary", format, bytes = data.LongLength, sha256 = Digest(data),
                    fileUrl = ArtifactReference.Create(dto.Subtask.TaskId, dto.Subtask.Id, TaskUploadFileType.Output, name, format)
                } };
            }
            Console.WriteLine($"Isolated stage {partition.Index}, negative={negative}, peak={memory >> 20} MiB, seconds={duration:F3}.");
            return new SubmitResultDto
            {
                SubtaskId = dto.Subtask.Id, LeaseId = dto.LeaseId, CompletedAtUtc = DateTimeOffset.UtcNow,
                Metrics = metrics, Outputs = outputs
            };
        }

        private async Task ObserveStartupAsync(Process child, CancellationToken ct)
        {
            long start = Stopwatch.GetTimestamp();
            while (!CheckModules(child))
            {
                if (child.HasExited || Stopwatch.GetElapsedTime(start) > TimeSpan.FromSeconds(15))
                    throw new InvalidDataException("The .NET compute worker did not load.");
                await Task.Delay(50, ct);
            }
            Interlocked.Increment(ref _verifiedProcesses);
        }

        private bool CheckModules(Process child)
        {
            string[] names;
            try
            {
                child.Refresh();
                names = child.Modules.Cast<ProcessModule>().Select(m => m.ModuleName).ToArray();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception &&
                child.HasExited) { return false; }
            Require(!names.Any(IsPythonAsset));
            Interlocked.Increment(ref _moduleChecks);
            return names.Contains("InfiniteGPU.Node.exe", StringComparer.OrdinalIgnoreCase) &&
                names.Contains("coreclr.dll", StringComparer.OrdinalIgnoreCase);
        }

        private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

        private void CompareLatent(byte[] data)
        {
            Require(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(17)) == 5);
            var reference = Path.Combine(_source, _image ? "image.latents.f32" : "text.latents.f32");
            Require(new FileInfo(reference).Length == data.Length - 41);
            var expected = MemoryMarshal.Cast<byte, float>(File.ReadAllBytes(reference).AsSpan());
            var received = MemoryMarshal.Cast<byte, float>(data.AsSpan(41));
            Require(received.Length > 0 && received.Length == expected.Length);
            for (int i = 0; i < received.Length; i++)
                _max = MathF.Max(_max, MathF.Abs(expected[i] - received[i]));
            Require(_max <= 2e-5f);
        }

        internal void Verify()
        {
            Require(_predictions == 2 && _processes.Count == 2 && _hits == 4 && _videoBytes > 0 &&
                _verifiedProcesses == 4 && _moduleChecks >= 4);
            Console.WriteLine($"PASS {_verifiedProcesses} .NET compute processes, {_moduleChecks} module snapshots, no Python.");
            Console.WriteLine($"PASS isolated {Program.Pipeline.Pipeline}, two AppContainers, {_hits} verified cache hits, " +
                $"MP4 {_videoBytes} bytes, latent max={_max:E4}.");
        }
    }
}
#endif
