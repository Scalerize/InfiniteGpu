using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Runtime.OnnxRuntime.Admission;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Inference.Worker;

/// <summary>One task, fixed local permissions, at most one resident session and no network client.</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        bool npuCatalog = args is ["--npu-pipe"];
        if (!npuCatalog && args is not ["--pipe"] || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        using var input = new BinaryReader(new BufferedStream(Console.OpenStandardInput(), 65536), Encoding.UTF8);
        using var output = new BinaryWriter(new BufferedStream(Console.OpenStandardOutput(), 65536), Encoding.UTF8);
        WorkerDevice? selected = null;
        bool? extended = null;
        WorkerStatus failure = WorkerStatus.IsolationFailed;
        long processLimit = 0;
        async Task<bool> RunGraphAsync()
        {
            failure = WorkerStatus.InvalidModel;
            var (device, graphLimit, tensorLimit, model) = InferenceProtocol.ReadStartup(input, () => processLimit);
            if (npuCatalog && !device.HasNpuCandidate) throw InferenceProtocol.Invalid();
            if (selected is { } current && device != current) throw InferenceProtocol.Invalid();
            selected = device;
            var admission = new ExecutionAdmission(model, graphLimit, tensorLimit, default,
                prepareDirectMl: device.Kind == DeviceKind.Gpu || device.Rates?.Gpu > 0,
            prepareNpu: device.HasNpuCandidate);
            admission.RequirePhase(device.Phase);
            model = admission.Executable;
            failure = WorkerStatus.UnavailableDevice;
            if (admission.ManagedProgram != null)
            {
                if (device.Required && device.Kind != DeviceKind.Cpu)
                    throw new NotSupportedException();
                device = WorkerDevice.Cpu with { Threads = device.Threads, Phase = device.Phase };
            }
            else if (admission.RequiresExtendedCpu)
            {
                if (device.Required) throw new NotSupportedException();
                device = WorkerDevice.Cpu with { Threads = device.Threads, Phase = device.Phase };
            }
            if (extended is { } bound && bound != admission.RequiresExtendedCpu)
            {
                // A replacement may change ABI. No feeds have crossed the pipe for this graph.
                output.Write((byte)WorkerStatus.ChangeRuntime);
                output.Flush();
                return false;
            }
            if (extended == null)
            {
                extended = admission.RequiresExtendedCpu;
                RuntimeBinding.Initialize(extended.Value);
            }
            failure = WorkerStatus.InvalidModel;
            var images = admission.Images == null ? null : new ImageDecoderInputs(admission.Images, graphLimit);
            if (images != null) model = images.Executable;
            failure = WorkerStatus.UnavailableDevice;
            bool automatic = device.Kind == DeviceKind.Automatic;
            bool gpuFailed = false, npuFailed = false, expandedNpu = false;
            InferenceLayout? rejectedLayout = null;
            var active = device;
            InferenceSessionCache? sessions = null;
            byte[] baseline = model;
            byte[] fingerprint = SHA256.HashData(model);
            var scope = Guid.NewGuid(); // The real task ID and owner never leave the parent.
            output.Write((byte)WorkerStatus.Ready);
            output.Flush();
            try
            {
                while (true)
                {
                    failure = WorkerStatus.InvalidTensor;
                    int command = input.BaseStream.ReadByte();
                    if (command < 0) return false;
                    if (command == InferenceProtocol.ReplaceModel) return true;
                    if (command != InferenceProtocol.Execute) throw InferenceProtocol.Invalid();
                    await ExecuteAsync().ConfigureAwait(false);
                }
            }
            finally { sessions?.Dispose(); }

            async Task ExecuteAsync()
            {
                var feeds = InferenceTensorsPipe.ReadInputs(input, tensorLimit);
                failure = WorkerStatus.InvalidModel;
                if (admission.ManagedProgram != null)
                {
                    var computed = admission.ExecuteManaged(feeds, device.Phase, default);
                    failure = WorkerStatus.InvalidTensor;
                    InferenceTensorsPipe.WriteResult(output, computed, tensorLimit);
                    return;
                }
                admission.Verify(feeds, default);
                if (device.TrainingAccelerator)
                {
                    failure = WorkerStatus.UnavailableDevice;
                    if (!admission.TrainingBoundaries || !device.Covers(admission.Arithmetic))
                        throw new NotSupportedException("The selected provider has no measurement for this phase.");
                    failure = WorkerStatus.Budget;
                    if (admission.TensorBytes <= 0 || admission.TensorBytes > graphLimit)
                        throw new InsufficientMemoryException("The region exceeds the reserved memory.");
                }
                double decodeSeconds = 0;
                if (images != null)
                {
                    failure = WorkerStatus.InvalidTensor;
                    long started = Stopwatch.GetTimestamp();
                    feeds = images.Prepare(feeds, admission);
                    decodeSeconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
                }
                // An accelerator may reject one concrete batch but accept another.
                // Keep failures scoped to the same layout as the compiled session.
                if (rejectedLayout != null && !rejectedLayout.Matches(feeds))
                {
                    gpuFailed = npuFailed = expandedNpu = false;
                    rejectedLayout = null;
                }
                OnnxInferenceResult result;
                var trace = new InferenceTrace(admission.Steps);
                while (true)
                {
                    var resident = automatic && sessions != null
                        ? sessions.Resident(scope, fingerprint, feeds, active) : null;
                    var target = device.Select(admission.Operations, admission.TensorBytes, admission.Steps,
                        gpuFailed || !admission.DirectMlEligible, npuFailed, admission.Arithmetic, resident);
                    if (target.Kind == DeviceKind.Gpu && !admission.DirectMlEligible)
                    {
                        failure = WorkerStatus.UnavailableDevice;
                        if (target.Required) throw new NotSupportedException();
                        target = WorkerDevice.Cpu with { Threads = device.Threads, Phase = device.Phase };
                    }
                    trace.Begin(target);
                    failure = target.Required ? WorkerStatus.UnavailableDevice : WorkerStatus.Execution;
                    try
                    {
                        var shared = admission.CommonModel ?? baseline;
                        if (target.Kind == DeviceKind.Cpu)
                        {
                            if (sessions != null && (active != target || !ReferenceEquals(model, shared)))
                            {
                                sessions.Dispose();
                                sessions = null;
                            }
                            if (sessions == null &&
                                admission.TryExecuteVectors(feeds, target.Threads, trace, default) is { } accelerated)
                            {
                                result = accelerated;
                                break;
                            }
                        }
                        var executable = target.Kind switch
                        {
                            DeviceKind.Gpu => admission.DirectMlModel ?? shared,
                            DeviceKind.Npu when expandedNpu => admission.NpuExpansion ?? shared,
                            _ => shared
                        };
                        if (sessions == null || active != target || !ReferenceEquals(model, executable))
                        {
                            sessions?.Dispose();
                            sessions = null;
                            active = target;
                            if (!ReferenceEquals(model, executable))
                            {
                                model = executable;
                                fingerprint = SHA256.HashData(model);
                            }
                            sessions = await SessionsAsync(model.Length, tensorLimit, target).ConfigureAwait(false);
                        }
                        result = await sessions.ExecuteAsync(model, feeds, default, scope,
                            target.Kind == DeviceKind.Gpu, fingerprint, target.Kind == DeviceKind.Npu, target.Required, trace)
                            .ConfigureAwait(false);
                        break;
                    }
                    catch (Exception error) when (target.Kind == DeviceKind.Npu && !expandedNpu &&
                        admission.NpuExpansion != null && trace.CanRetryCompilation && InferenceDevices.IsDeviceError(error))
                    {
                        // Only the graph representation changes. No input has been executed.
                        sessions?.Dispose();
                        sessions = null;
                        expandedNpu = true;
                        rejectedLayout ??= new InferenceLayout(feeds);
                    }
                    catch (Exception error) when (automatic && target.Required && InferenceDevices.IsDeviceError(error))
                    {
                        // Strict placement failed. Release the EP and rerank at most once per
                        // granted device for this layout. Explicit reservations never reach here.
                        sessions?.Dispose();
                        sessions = null;
                        trace.Reject();
                        rejectedLayout ??= new InferenceLayout(feeds);
                        if (target.Kind == DeviceKind.Gpu) gpuFailed = true;
                        else npuFailed = true;
                    }
                }
                // Logical training programs report the admitted tensor footprint. An adapter-wide
                // allocation delta may include simultaneous work from unrelated applications.
                if (device.TrainingAccelerator)
                    result = result with { AcceleratorBytes = checked((long)admission.TensorBytes) };
                else if (device.Kind != DeviceKind.Cpu && result.Device == "gpu" && WindowsAdapter.Enumerate(device.Index).FirstOrDefault(
                    adapter => adapter.Luid == device.Luid && adapter.VendorId == device.Vendor)?.Info
                    is { BudgetGb: double budget, AvailableGb: double free } && budget > free)
                    result = result with { AcceleratorBytes = (long)((budget - free) * 1073741824d) };
                if (decodeSeconds > 0) result = result with { ComputeSeconds = result.ComputeSeconds + decodeSeconds };
                failure = WorkerStatus.InvalidTensor;
                admission.VerifyOutputs(result.Outputs);
                InferenceTensorsPipe.WriteResult(output, result, tensorLimit);
            }
        }
        try
        {
            // Never parse a model or load a provider outside the verified AppContainer and Job.
            AppContainerToken.RequireCurrent(npuCatalog);
            processLimit = WindowsWorkerJob.ReadCurrentLimit();
            output.Write((byte)WorkerStatus.Isolated);
            output.Flush();
            // Dispose the old native session before receiving another stage's weights.
            while (await RunGraphAsync().ConfigureAwait(false)) { }
            return 0;
        }
        catch (Exception error)
        {
            // Fixed codes only. Neither model content, ORT diagnostics nor filesystem paths escape.
            var status = error switch
            {
                OutOfMemoryException or OverflowException => WorkerStatus.Budget,
                NotSupportedException when failure is not (WorkerStatus.UnavailableDevice or WorkerStatus.IsolationFailed)
                    => WorkerStatus.UnsupportedModel,
                _ => failure
            };
            try { output.Write((byte)status); output.Flush(); }
            catch (IOException) { }
            return 1;
        }
    }

    private static async Task<InferenceSessionCache> SessionsAsync(int size, int tensorLimit, WorkerDevice device)
    {
        static int MiB(int bytes) => (bytes - 1) / 1048576 + 1;
        var limits = new SessionLimits(MiB(size), MiB(tensorLimit), MiB(size), 600);
        InferenceSession Cpu(byte[] model) => InferenceDevices.CreateCpu(model, device.Threads);
        try
        {
            if (device.Kind == DeviceKind.Gpu)
            {
                var target = WindowsAdapter.Enumerate(device.Index).SingleOrDefault(
                    gpu => gpu.VendorId == device.Vendor && gpu.Luid == device.Luid)
                    ?? throw new NotSupportedException("Selected GPU is unavailable.");
                return new(limits, Cpu, (model, strict) => WindowsAdapter.Read(target) != null
                        ? InferenceDevices.CreateGpu(model, target.Index, strict, device.Threads)
                        : throw new NotSupportedException("The selected GPU changed."),
                    verifyGpu: session => WindowsAdapter.Read(target) != null &&
                        InferenceDevices.HasGpuPlacement(session, target.VendorId));
            }
            if (device.Kind == DeviceKind.Npu)
            {
                var target = new NpuDevice(new("NPU", device.Provider!, string.Empty, null), device.Vendor, device.Hardware);
                await target.ReopenAsync().ConfigureAwait(false);
                return new(limits, Cpu, createNpu: target.CreateSession, verifyNpu: session => target.IsPresent() && target.HasPlacement(session));
            }
        }
        catch (Exception error) when (!device.Required && InferenceDevices.IsDeviceError(error))
        {
            // An optional accelerator may disappear between discovery and worker startup.
        }
        return new(limits, Cpu);
    }
}
