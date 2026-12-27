using System.Security.Cryptography;
using System.Diagnostics;
using System.Text;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Inference.Worker;

/// <summary>One task, a fixed local device, at most one graph and no network client.</summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args is not ["--pipe"] || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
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
            if (selected is { } current && device != current) throw InferenceProtocol.Invalid();
            selected = device;
            var admission = new ExecutionAdmission(model, graphLimit, tensorLimit, default);
            model = admission.Executable;
            failure = WorkerStatus.UnavailableDevice;
            if (admission.RequiresExtendedCpu)
            {
                if (device.Required) throw new NotSupportedException();
                device = WorkerDevice.Cpu with { Threads = device.Threads };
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
            using var sessions = await SessionsAsync(model.Length, tensorLimit, device).ConfigureAwait(false);
            byte[] fingerprint = SHA256.HashData(model);
            var scope = Guid.NewGuid(); // The real task ID and owner never leave the parent.
            output.Write((byte)WorkerStatus.Ready);
            output.Flush();
            while (true)
            {
                failure = WorkerStatus.InvalidTensor;
                int command = input.BaseStream.ReadByte();
                if (command < 0) return false;
                if (command == InferenceProtocol.ReplaceModel) return true;
                if (command != InferenceProtocol.Execute) throw InferenceProtocol.Invalid();
                await ExecuteAsync().ConfigureAwait(false);
            }

            async Task ExecuteAsync()
            {
                var feeds = InferenceTensorsPipe.ReadInputs(input, tensorLimit);
                failure = WorkerStatus.InvalidModel;
                admission.Verify(feeds, default);
                double decodeSeconds = 0;
                if (images != null)
                {
                    failure = WorkerStatus.InvalidTensor;
                    long started = Stopwatch.GetTimestamp();
                    feeds = images.Prepare(feeds, admission);
                    decodeSeconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
                }
                failure = device.Required ? WorkerStatus.UnavailableDevice : WorkerStatus.Execution;
                var result = await sessions.ExecuteAsync(model, feeds, default, scope,
                    device.Kind == DeviceKind.Gpu, fingerprint, device.Kind == DeviceKind.Npu, device.Required).ConfigureAwait(false);
                if (result.Device == "gpu" && WindowsAdapter.Enumerate(device.Index).FirstOrDefault(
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
            AppContainerToken.RequireCurrent();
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
        if (device.Kind == DeviceKind.Gpu)
        {
            var target = WindowsAdapter.Enumerate(device.Index).SingleOrDefault(
                gpu => gpu.VendorId == device.Vendor && gpu.Luid == device.Luid)
                ?? throw new NotSupportedException("Selected GPU is unavailable.");
            return new(limits, model => InferenceDevices.CreateCpu(model, device.Threads),
                model => WindowsAdapter.Read(target) != null ? InferenceDevices.CreateGpu(model, target.Index, device.Threads)
                    : throw new NotSupportedException("The selected GPU changed."),
                verifyGpu: session => WindowsAdapter.Read(target) != null &&
                    InferenceDevices.HasGpuPlacement(session, target.VendorId));
        }
        if (device.Kind == DeviceKind.Npu)
        {
            var target = new NpuDevice(new("NPU", device.Provider!, string.Empty, null), device.Vendor, device.Hardware);
            await target.ReopenAsync().ConfigureAwait(false);
            return new(limits, model => InferenceDevices.CreateCpu(model, device.Threads), createNpu: data => target.CreateSession(data),
                verifyNpu: target.HasPlacement);
        }
        return new(limits, model => InferenceDevices.CreateCpu(model, device.Threads));
    }
}
