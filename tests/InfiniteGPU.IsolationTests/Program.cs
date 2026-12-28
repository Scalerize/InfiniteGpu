using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private static ExecutionSettings Settings() => new()
    {
        MaxArtifactMiB = 64, MaxInputMiB = 32, TransferSeconds = 20,
        MaxSessionModelMiB = 32, SessionIdleSeconds = 30, DirectMlAdapterIndex = -2
    };

    private static NamedOnnxValue Feed<T>(string name, T[] data, params int[] shape)
        => NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(data, shape));

    private static void Check(bool success, string detail)
    {
        if (!success) throw new InvalidOperationException(detail);
    }

    private static async Task Reject<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static async Task Main(string[] args)
    {
        RequireCleanStart();
        VerifyContractDeployment();
        VerifyFileHandles();
        if (args is ["--extended-oracle"])
        {
            VerifyExtendedOracle();
            return;
        }
        if (args.Contains("--launch-only")) return;
        if (args is ["--standalone-limit"])
        {
            // This process exits immediately. Its job must not satisfy the stronger
            // AppContainer worker handshake or affect the controlling test runner.
            const long limit = 1024L * WindowsWorkerJob.MiB;
            using var job = WindowsWorkerJob.LimitCurrentProcess(limit);
            using var current = Process.GetCurrentProcess();
            var allocation = new byte[1024 * 1024];
            allocation.AsSpan().Fill(1);
            Check(current.MaxWorkingSet.ToInt64() == limit, "Incorrect standalone working-set limit.");
            Check(WindowsWorkerJob.PeakCommit(job) > 0, "Standalone Windows job is inactive.");
            GC.KeepAlive(allocation);
            await Reject<InvalidOperationException>(() => Task.FromResult(WindowsWorkerJob.ReadCurrentLimit()));
            Console.WriteLine("PASS standalone Windows job, working set and isolated worker handshake separation.");
            return;
        }
        OrtEnv.Instance().DisableTelemetryEvents();
        if (args.Contains("--region-reuse"))
        {
            await VerifyRegionReuseAsync();
            return;
        }
        if (args.Contains("--automatic-onnx"))
        {
            await VerifyAutomaticOnnxAsync();
            return;
        }
        if (args is ["--image-decoder", var directory, ..] && args.Length <= 3)
        {
            await VerifyImageDecoders(directory, args.ElementAtOrDefault(2));
            return;
        }
        if (args is ["--float4", _] or ["--float4", _, "--gpu"])
        {
            await VerifyFloat4(args[1], args.Length == 3);
            return;
        }
        if (args.Contains("--runtime-switch"))
        {
            await VerifyRuntimeSwitch();
            return;
        }
        if (args.Contains("--npu-policy"))
        {
            await VerifyAccelerator(false);
            await VerifyNpuReservation();
            await VerifyNpuCatalog();
            await VerifyNpuHardware();
            return;
        }
        if (args.Contains("--sandbox-smoke"))
        {
            await VerifyAccelerator(false);
            await VerifyNpuReservation();
            if (args.Contains("--gpu")) await VerifyAccelerator(true);
            return;
        }
        await VerifyLifecycle();
        await VerifyTermination();
        await VerifyAdmission();
        await VerifyAutomaticOnnxAsync();
        await VerifyRuntimeSwitch();
        await VerifyAccelerator(false);
        await VerifyNpuReservation();
        if (args.Contains("--gpu")) await VerifyAccelerator(true);
        if (args.Contains("--bert")) await VerifyBert(args.Contains("--gpu"));
        Console.WriteLine("PASS bounded Windows ONNX host.");
    }

    private static void VerifyContractDeployment()
    {
        const string name = "InfiniteGPU.ModelContracts";
        var host = typeof(InfiniteGPU.Contracts.Models.PipelineAdapter).Assembly.GetName();
        var worker = InferenceProcess.StartInfo();
        var hostPath = Path.Combine(AppContext.BaseDirectory, name + ".dll");
        var workerPath = Path.Combine(worker.WorkingDirectory, name + ".dll");
        var reference = AssemblyName.GetAssemblyName(workerPath);
        Check(host.Name == name && host.FullName == reference.FullName, "Host and worker contracts disagree.");
        // The build can change without incrementing AssemblyVersion during local development.
        // Reject stale copied payloads even when the CLR would accept the old identity.
        Check(File.ReadAllBytes(hostPath).AsSpan().SequenceEqual(File.ReadAllBytes(workerPath)),
            "The isolated inference worker was built from different model contracts.");
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.ChangeExtension(worker.FileName, "deps.json")));
        var root = manifest.RootElement;
        var target = root.GetProperty("targets").GetProperty(root.GetProperty("runtimeTarget").GetProperty("name").GetString()!);
        foreach (var owner in new[] { "InfiniteGPU.Compute", "InfiniteGPU.Contracts" })
        {
            var library = target.EnumerateObject().Single(p => p.Name.StartsWith(owner + "/", StringComparison.Ordinal));
            var version = library.Value.GetProperty("dependencies").GetProperty(name).GetString();
            Check(target.GetProperty(name + "/" + version).GetProperty("runtime").TryGetProperty(name + ".dll", out _),
                $"Missing shared contract in the dependency graph of {owner}.");
        }
        Console.WriteLine("PASS isolated inference runtime resolves the shared model contracts from its own payload.");
    }

    private static void RequireCleanStart()
    {
        const string marker = "INFINITEGPU_DUMMY_TOKEN";
        const string setting = "INFINITEGPU_Training__IntraOpThreads";
        string? previous = Environment.GetEnvironmentVariable(setting);
        Environment.SetEnvironmentVariable(marker, "test-only-marker");
        try
        {
            Environment.SetEnvironmentVariable(setting, "002");
            string[] folders = ["SystemRoot", "WINDIR", "TMP", "TEMP", "ProgramFiles", "ProgramFiles(x86)"];
            string[] allowed = [.. folders, "DOTNET_EnableDiagnostics", "ORT_DISABLE_TELEMETRY"];
            var launch = InferenceProcess.StartInfo();
            Check(launch.Environment.Keys.All(allowed.Contains) && launch.Environment["DOTNET_EnableDiagnostics"] == "0" &&
                launch.Environment["ORT_DISABLE_TELEMETRY"] == "1" &&
                launch.ArgumentList.SequenceEqual(["--pipe"]) && launch.RedirectStandardInput && launch.RedirectStandardOutput &&
                launch.RedirectStandardError && !launch.UseShellExecute && launch.CreateNoWindow, "Host state leaked to worker.");
            var training = new ProcessStartInfo();
            WorkerEnvironment.Configure(training, training: true);
            string[] limits = [setting, "INFINITEGPU_Training__MaxTensors", "INFINITEGPU_Training__MaxBatchBytes",
                "INFINITEGPU_Training__MaxJobMinutes"];
            Check(training.Environment.Keys.All(key => allowed.Contains(key) || limits.Contains(key)) &&
                training.Environment["ORT_DISABLE_TELEMETRY"] == "1" &&
                training.Environment[setting] == "2" && training.Environment["TEMP"] == Path.GetTempPath(),
                "Unexpected training environment.");
            Environment.SetEnvironmentVariable(setting, "test-only-marker");
            try { WorkerEnvironment.Configure(training, training: true); }
            catch (InvalidOperationException error) when (!error.Message.Contains("test-only-marker", StringComparison.Ordinal))
            {
                Console.WriteLine("PASS child environment allowlists and training configuration validation.");
                return;
            }
            throw new InvalidOperationException("Non-numeric training configuration propagated.");
        }
        finally
        {
            Environment.SetEnvironmentVariable(marker, null);
            Environment.SetEnvironmentVariable(setting, previous);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(Microsoft.Win32.SafeHandles.SafeFileHandle handle, out uint flags);

    private static void VerifyFileHandles()
    {
        const uint inheritable = 1;
        foreach (var sharing in new[] { FileShare.None, FileShare.Read, FileShare.Read | FileShare.Delete })
        {
            string path = Path.Combine(Path.GetTempPath(), $"InfiniteGPU-Handle-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, sharing, 1,
                       FileOptions.Asynchronous | FileOptions.DeleteOnClose))
                Check(GetHandleInformation(stream.SafeFileHandle, out uint flags) && (flags & inheritable) == 0,
                    "The ONNX file sharing mode produced an inheritable handle.");
            Check(!File.Exists(path), "Temporary test file remains.");
        }
        Console.WriteLine("PASS non-inheritable model and checkpoint file sharing modes.");
    }

    private static string VerifyProfile(string? path)
    {
        string host = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        Check(path != null && Path.IsPathFullyQualified(path) && Directory.Exists(path) &&
            !Path.TrimEndingDirectorySeparator(path).Equals(host, StringComparison.OrdinalIgnoreCase),
            "The worker must have a private AppContainer temporary directory.");
        return path!;
    }

    private static void VerifyRemoved(string path)
    {
        // The idle timer detaches the cache entry before it waits for process exit.
        var profile = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(path));
        Check(SpinWait.SpinUntil(() => !Directory.Exists(path) && !Directory.Exists(profile), TimeSpan.FromSeconds(5)),
            "AppContainer temporary storage survived worker disposal.");
    }

    private static void VerifyImageRemoved(string path)
    {
        string? source = Path.GetDirectoryName(InferenceProcess.StartInfo().FileName);
        if (string.Equals(source, path, StringComparison.OrdinalIgnoreCase)) return;
        Check(!Directory.Exists(path), "Temporary ONNX runtime copy survived worker disposal.");
    }

    private static async Task VerifyLifecycle()
    {
        var settings = Settings();
        using var pool = new InferenceWorkerPool(settings);
        var task = Guid.NewGuid();
        var model = InferenceDevices.ProbeModel();
        var hash = SHA256.HashData(model);
        NamedOnnxValue[] feeds = [Feed("x", new float[] { 1, 2, 3, 4 }, 2, 2)];
        Task<OnnxInferenceResult> Execute(Guid? owner, CancellationToken token = default) =>
            pool.ExecuteAsync(model, feeds, owner, hash, WorkerDevice.Cpu, 4096, token);
        var first = await Execute(task);
        Check(first.Device == "cpu" && ((float[])first.Outputs.Single().Data!).SequenceEqual([7f, 10, 15, 22]), "Incorrect CPU result.");
        int firstPid = pool.ActiveId ?? throw new InvalidOperationException("No child process.");
        string firstDirectory = VerifyProfile(pool.ActiveTempDirectory);
        Check(firstPid != Environment.ProcessId, "CPU ran inside the host.");
        using var child = Process.GetProcessById(firstPid);
        var clock = Stopwatch.StartNew();
        var second = await Execute(task);
        Check(second.Device == "cpu" && pool.ActiveId == firstPid && pool.Starts == 1 && pool.Reuses == 1, "Session not reused.");
        Console.WriteLine($"PASS isolated CPU, process reused, warm 2x2 round trip {clock.Elapsed.TotalMilliseconds:F3} ms.");
        var addition = ModelProto.Parser.ParseFrom(model);
        addition.Graph.Node[0].OpType = "Add";
        var changed = await pool.ExecuteAsync(addition.ToByteArray(), feeds, task, null, WorkerDevice.Cpu, 8192, default);
        Check(pool.ActiveId == firstPid && pool.Replacements == 1 && pool.Reuses == 1 &&
            ((float[])changed.Outputs.Single().Data!).SequenceEqual([2f, 4, 6, 8]), "Model replacement failed.");
        var restored = await Execute(task);
        Check(pool.ActiveId == firstPid && pool.Replacements == 2 && pool.Starts == 1 &&
            ((float[])restored.Outputs.Single().Data!).SequenceEqual([7f, 10, 15, 22]), "Previous graph leaked into a different stage.");
        Check(pool.ActiveTempDirectory == firstDirectory, "A graph replacement changed its task-scoped AppContainer.");
        await Execute(Guid.NewGuid());
        Check(pool.Starts == 2 && pool.ActiveId != firstPid && child.WaitForExit(3000), "Session reused across tasks.");
        string nextDirectory = VerifyProfile(pool.ActiveTempDirectory);
        Check(nextDirectory != firstDirectory, "AppContainer profile was shared between tasks.");
        VerifyRemoved(firstDirectory);
        pool.Release(cancelActive: true);
        Check(pool.ActiveId == null, "Idle worker was not released.");
        VerifyRemoved(nextDirectory);
        await Execute(null);
        Check(pool.ActiveId == null && pool.Starts == 3, "An anonymous task retained state.");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Reject<OperationCanceledException>(() => Execute(task, cancel.Token));
        Check(pool.Starts == 3, "Cancelled task started a process.");
        Console.WriteLine("PASS clean environment, task scope, release, cancellation.");
    }

    private static async Task VerifyTermination()
    {
        var settings = Settings();
        settings.SessionIdleSeconds = 1;
        using var pool = new InferenceWorkerPool(settings);
        var budget = pool.Budget(4096, false);
        var model = InferenceDevices.ProbeModel();
        NamedOnnxValue[] feeds = [Feed("x", new float[4], 2, 2)];
        string directory, image;
        using (var child = new InferenceProcess(WorkerDevice.Cpu, budget))
        using (var process = Process.GetProcessById(child.Id))
        {
            directory = VerifyProfile(child.TempDirectory);
            image = child.ImageDirectory;
            await Reject<TimeoutException>(() => child.ExecuteAsync(model, feeds, TimeSpan.FromTicks(1), default));
            Check(process.WaitForExit(3000), "Worker outlived its deadline.");
        }
        VerifyRemoved(directory);
        VerifyImageRemoved(image);
        using (var child = new InferenceProcess(WorkerDevice.Cpu, budget))
        using (var process = Process.GetProcessById(child.Id))
        using (var cancel = new CancellationTokenSource())
        {
            directory = VerifyProfile(child.TempDirectory);
            image = child.ImageDirectory;
            var pending = child.ExecuteAsync(model, feeds, TimeSpan.FromSeconds(20), cancel.Token);
            cancel.Cancel();
            await Reject<OperationCanceledException>(() => pending);
            Check(process.WaitForExit(3000), "Worker survived cancellation.");
        }
        VerifyRemoved(directory);
        VerifyImageRemoved(image);
        await pool.ExecuteAsync(model, feeds, Guid.NewGuid(), null, WorkerDevice.Cpu, 4096, default);
        directory = VerifyProfile(pool.ActiveTempDirectory);
        using var idle = Process.GetProcessById(pool.ActiveId!.Value);
        Check(idle.WaitForExit(5000) && pool.ActiveId == null, "Idle worker was retained.");
        VerifyRemoved(directory);
        Console.WriteLine("PASS native process termination and AppContainer cleanup on deadline, cancellation and idle expiration.");
    }

    private static async Task VerifyAdmission()
    {
        var settings = Settings();
        using var pool = new InferenceWorkerPool(settings);
        var model = ModelProto.Parser.ParseFrom(InferenceDevices.ProbeModel());
        NamedOnnxValue[] feeds = [Feed("x", new float[4], 2, 2)];
        Task<OnnxInferenceResult> Run(long budget = 8192) => pool.ExecuteAsync(model.ToByteArray(), feeds,
            Guid.NewGuid(), null, WorkerDevice.Cpu, budget, default);
        await Reject<InsufficientMemoryException>(() => Run(32));
        Check(pool.Starts == 0, "Ineligible stage created a process.");
        model.Graph.Initializer.Add(new TensorProto
        {
            Name = "data", DataType = 1, Dims = { 1 }, DataLocation = TensorProto.Types.DataLocation.External,
            ExternalData = { new StringStringEntryProto { Key = "location", Value = "unused.bin" } }
        });
        await Reject<NotSupportedException>(() => Run());
        Check(pool.ActiveId == null, "Rejected worker was retained.");
        model.Graph.Initializer.Clear();
        model.Graph.Node[0].Domain = "local.test";
        await Reject<NotSupportedException>(() => Run());
        model.Graph.Node[0].Domain = string.Empty;
        var recovered = await Run();
        Check(recovered.Device == "cpu" && pool.Starts == 3, "Could not recover after rejection.");
        Console.WriteLine("PASS reservation, external data rejection, unsupported operator and clean restart.");
    }

    private static async Task VerifyNpuReservation()
    {
        using var pool = new InferenceWorkerPool(Settings());
        var task = Guid.NewGuid();
        var model = InferenceDevices.ProbeModel();
        NamedOnnxValue[] feeds = [Feed("x", new float[] { 1, 2, 3, 4 }, 2, 2)];
        var absent = new WorkerDevice(DeviceKind.Npu, Vendor: 0x8086, Hardware: uint.MaxValue,
            Provider: "OpenVINOExecutionProvider");
        Task<OnnxInferenceResult> Run(bool required) =>
            pool.ExecuteAsync(model, feeds, task, null, absent with { Required = required }, 65536, default);
        var optional = await Run(false);
        Check(optional.Device == "cpu" && ((float[])optional.Outputs.Single().Data!).SequenceEqual([7f, 10, 15, 22]),
            "Unavailable optional NPU did not use CPU.");
        Check((await Run(false)).Device == "cpu" && pool.Reuses == 1, "Optional worker could not be reused.");
        await Reject<NotSupportedException>(() => Run(true));
        Check(pool.Starts == 2 && pool.Reuses == 1 && pool.ActiveId == null,
            "Required NPU reused an optional worker or retained a failed session.");
        Console.WriteLine("PASS absent NPU: optional CPU fallback, strict reservation rejected in a fresh AppContainer.");
    }

    private static async Task VerifyNpuHardware()
    {
        var settings = Settings();
        using var runtime = new OnnxRuntimeService(settings);
        var inventory = AcceleratorSelection.For(settings, settings.DirectMlAdapterIndex);
        await inventory.InitializeAsync();
        await runtime.InitializeOnnxRuntimeAsync();
        if (inventory.NpuMetrics() is not { } npu)
        {
            await Reject<NotSupportedException>(() => runtime.ExecuteOnnxModelAsync(InferenceDevices.ProbeModel(),
                [Feed("x", new float[] { 1, 2, 3, 4 }, 2, 2)], allowGpu: false, allowNpu: true,
                requireAccelerator: true, memoryBudgetBytes: 65536));
            Check(runtime.InferenceStatistics.Starts == 0, "A CPU worker was started for a missing NPU.");
            Console.WriteLine("PASS strict NPU request rejected by inventory. SKIP physical NPU: no verified device.");
            return;
        }

        Check(!runtime.IsNpuReady, "A host-only NPU became available before isolated verification.");
        var verified = await runtime.VerifyNpuAsync(npu, settings.SharingMemoryBytes, default)
            ?? throw new InvalidOperationException("The selected NPU is inaccessible in the worker.");
        Check(runtime.IsNpuReady, "A verified device was not available.");
        bool quantized = !verified.Gflops.HasValue;
        for (int sample = 0; sample < 2; sample++)
        {
            var result = await runtime.ExecuteOnnxModelAsync(NpuCalibration.Model(quantized),
                [NpuCalibration.Input(quantized, sample)], allowGpu: false, allowNpu: true,
                requireAccelerator: true, memoryBudgetBytes: 32L << 20);
            Check(result.Device == "npu" && result.Outputs is [var output] &&
                NpuCalibration.Correct(output, quantized, sample), "NPU isolated result mismatch.");
        }
        Console.WriteLine($"PASS isolated NPU placement and {(quantized ? "INT8" : "FP32")} MatMul on {verified.Provider}.");
        if (quantized)
        {
            Console.WriteLine("SKIP FP32 region on NPU: only INT8 calibration succeeded.");
            return;
        }
        var target = inventory.ActiveNpu ?? throw new InvalidOperationException("The selected NPU disappeared.");
        var device = OrtEnv.Instance().GetEpDevices().Single(ep =>
            ep.EpName == target.Info.Provider && ep.HardwareDevice.Type == OrtHardwareDeviceType.NPU &&
            ep.HardwareDevice.VendorId == target.VendorId && ep.HardwareDevice.DeviceId == target.DeviceId);
        await VerifyPortableRegion(runtime, OrtRegionBackend.Npu(device));
    }

    private static async Task VerifyAccelerator(bool require)
    {
        var settings = Settings();
        using var runtime = new OnnxRuntimeService(settings);
        var model = InferenceDevices.ProbeModel();
        NamedOnnxValue[] feeds = [Feed("x", new float[] { 1, 2, 3, 4 }, 2, 2)];
        var task = Guid.NewGuid();
        var result = await runtime.ExecuteOnnxModelAsync(model, feeds, taskId: task, allowGpu: require,
            requireAccelerator: require, memoryBudgetBytes: 65536);
        Check(result.Device == (require ? "gpu" : "cpu") && ((float[])result.Outputs.Single().Data!).SequenceEqual([7f, 10, 15, 22]),
            "Reserved accelerator was not used.");
        if (require && !runtime.IsNpuReady)
            await Reject<NotSupportedException>(() => runtime.ExecuteOnnxModelAsync(model, feeds, taskId: task,
                allowNpu: true, requireAccelerator: true));
        Console.WriteLine($"PASS AppContainer ONNX on {result.Device}, reservation and MatMul verified.");
        var backend = require ? OrtRegionBackend.DirectML(runtime.SelectedGpuIndex ??
            throw new InvalidOperationException("The selected GPU disappeared.")) : OrtRegionBackend.Cpu(1);
        await VerifyPortableRegion(runtime, backend);
    }

    private static async Task VerifyBert(bool gpu)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InfiniteGPU", "PartitionTests", "bert.onnx");
        if (new FileInfo(path).Length != 449599) throw new InvalidDataException("BERT size mismatch.");
        var model = File.ReadAllBytes(path);
        var digest = SHA256.HashData(model);
        Check(Convert.ToHexStringLower(digest) == "083459756ab4f6e37a2ebbd0c9ab4cebbda7638d2015958dd2a7ac9047588f93",
            "BERT digest mismatch.");
        NamedOnnxValue[] values = [
            Feed("input_ids", new long[] { 2, 34, 52, 17, 66, 3 }, 1, 6),
            Feed("attention_mask", new long[] { 1, 1, 1, 1, 1, 1 }, 1, 6),
            Feed("token_type_ids", new long[6], 1, 6)];
        using var runtime = new OnnxRuntimeService(Settings());
        var task = Guid.NewGuid();
        async Task<OnnxInferenceResult> Measure(bool accelerated)
        {
            Task<OnnxInferenceResult> Run() => runtime.ExecuteOnnxModelAsync(model, values,
                taskId: task, allowGpu: accelerated, requireAccelerator: accelerated, verifiedHash: digest);
            int reuse = runtime.InferenceStatistics.Reuses;
            long first = Stopwatch.GetTimestamp();
            var result = await Run();
            double cold = Stopwatch.GetElapsedTime(first).TotalMilliseconds;
            var firstOutput = (float[])result.Outputs.Single().Data!;
            Check(firstOutput.Length == 192 && firstOutput.All(float.IsFinite), "Non-finite or incomplete BERT output.");
            await Run();
            // 100 calls give distinct observed nearest ranks for p95 and p99. Include IPC, exclude validation.
            double[] times = new double[100];
            long allocated = GC.GetTotalAllocatedBytes(precise: true);
            for (int pass = 0; pass < times.Length; pass++)
            {
                var start = Stopwatch.GetTimestamp();
                result = await Run();
                times[pass] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var current = (float[])result.Outputs.Single().Data!;
                Check(current.Length == firstOutput.Length, "BERT output length changed on session reuse.");
                for (int i = 0; i < current.Length; i++)
                    Check(Math.Abs(current[i] - firstOutput[i]) < 1e-4, "BERT output diverged on session reuse.");
            }
            allocated = GC.GetTotalAllocatedBytes(precise: true) - allocated;
            Array.Sort(times);
            var stats = runtime.InferenceStatistics;
            Check(stats.Reuses == reuse + 1 + times.Length, "A warm call recreated the isolated session.");
            long last = Stopwatch.GetTimestamp();
            runtime.ReleaseCachedSession();
            double cleanup = Stopwatch.GetElapsedTime(last).TotalMilliseconds;
            Check(runtime.InferenceStatistics.ResidentBytes == 0, "Isolated worker survived explicit release.");
            Console.WriteLine($"PASS BERT AppContainer {result.Device}: cold {cold:F1} ms, warm p50 {times[49]:F3} ms, " +
                $"p95 {times[94]:F3} ms, p99 {times[98]:F3} ms including IPC ({times.Length} calls), " +
                $"test host managed allocations {allocated} bytes, " +
                $"worker RSS {stats.ResidentBytes / 1048576d:F1} MiB, release {cleanup:F1} ms.");
            return result;
        }
        var reference = await Measure(false);
        if (!gpu) return;
        var candidate = await Measure(true);
        var actual = (float[])candidate.Outputs.Single().Data!;
        var expected = (float[])reference.Outputs.Single().Data!;
        double error = actual.Zip(expected, (l, r) => Math.Abs(l-r)).Max();
        Check(candidate.Device == (gpu ? "gpu" : "cpu") && actual.Length == 192 && expected.Length == 192 && error < 1e-4,
            "BERT mismatch.");
        Console.WriteLine($"PASS isolated BERT on {candidate.Device}, 192 values, max absolute error {error:G4}.");
    }
}
