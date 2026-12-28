using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Runtime;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
#if WINDOWS
using InfiniteGPU.Runtime.OnnxRuntime;
#endif

namespace InfiniteGPU.Desktop.Services
{
    public sealed partial class OnnxRuntimeService(ExecutionSettings settings) : IDisposable
    {
        private volatile bool _initialized;
        private readonly SemaphoreSlim _initializationLock = new(1, 1);
#if WINDOWS || ISOLATE_ONNX
        private readonly InferenceWorkerPool _sessions = new(settings);
        internal (int Starts, int Replacements, int Reuses, long ResidentBytes) InferenceStatistics =>
            (_sessions.Starts, _sessions.Replacements, _sessions.Reuses, _sessions.WorkingSet);
#else
        private readonly InferenceSessionCache _sessions = new(settings, InferenceDevices.CreateCpu);
        internal (int Starts, int Replacements, int Reuses, long ResidentBytes) InferenceStatistics => default;
#endif

#if WINDOWS
        private readonly AcceleratorSelection _devices = AcceleratorSelection.For(settings, settings.DirectMlAdapterIndex);
        private sealed record IncompleteProbes(RegionCalibration.Qualification Probes, bool Gpu, bool Npu,
            bool Training, long At);
        private sealed record ProviderCalibration(AutomaticRates Rates, AdapterSnapshot? Gpu, NpuDevice? Npu,
            TrainingRegionTimingsDto? Training, int Threads, IncompleteProbes? Remaining);

        internal bool CanContinueCalibration(TimeSpan delay) => CurrentCalibration?.Remaining is { } pending &&
            Stopwatch.GetElapsedTime(pending.At) >= delay;

        private volatile ProviderCalibration? _calibration;

        private ProviderCalibration? CurrentCalibration =>
            _calibration is { } current && current.Threads == settings.SharingThreads ? current : null;

        private WorkerDevice ForTraining(WorkerDevice device, RegionPhase phase)
        {
            if (phase is not (RegionPhase.Forward or RegionPhase.Backward))
                throw new System.IO.InvalidDataException("Invalid training phase.");
            if (device.Kind == DeviceKind.Cpu) return device with { Phase = phase };
            var local = CurrentCalibration;
            if (local?.Training is not { Valid: true } proof || !device.Required ||
                device.Kind == DeviceKind.Gpu && (local.Gpu == null || local.Gpu.Luid != device.Luid ||
                    !ReferenceEquals(local.Gpu, _devices.ActiveGpu)) ||
                device.Kind == DeviceKind.Npu && (local.Npu == null || VerifiedNpu is not { Floating: true } npu ||
                    !ReferenceEquals(local.Npu, npu.Device)))
                throw new NotSupportedException("The selected adapter has no current phase measurement.");
            device = device with
            {
                Phase = phase, PhaseTimings = phase == RegionPhase.Forward ? proof.Forward : proof.Backward
            };
            return device.ValidPhase ? device :
                throw new NotSupportedException("The selected phase is unavailable on this adapter.");
        }

        private WorkerDevice AutomaticDevice(AutomaticOnnxDto permission, long budget)
        {
            if (CurrentCalibration is not { Rates: { Valid: true } rates } local || budget <= 0)
                return WorkerDevice.Cpu;
            var gpu = permission.Gpu && rates.Gpu > 0 && ReferenceEquals(local.Gpu, _devices.ActiveGpu)
                ? local.Gpu : null;
            if (gpu != null && !(WindowsAdapter.Read(gpu)?.AvailableGb * 1073741824d >= budget)) gpu = null;
            var proof = permission.Npu && rates.Npu > 0 ? VerifiedNpu : null;
            var npu = proof is { Floating: true } && ReferenceEquals(local.Npu, proof.Device) ? proof.Device : null;
            if (gpu == null && npu == null) return WorkerDevice.Cpu;
            return new(DeviceKind.Automatic, Index: gpu?.Index ?? -1, Luid: gpu?.Luid ?? 0,
                Vendor: gpu?.VendorId ?? 0, Hardware: npu?.DeviceId ?? 0, Provider: npu?.Info.Provider,
                Rates: new(rates.Cpu, gpu == null ? 0 : rates.Gpu, npu == null ? 0 : rates.Npu,
                    npu?.VendorId ?? 0, rates.Measurements))
            { QueryNpuPackages = npu != null && proof!.QueryPackages };
        }
        public int? SelectedGpuIndex => IsGpuReady ? _devices.SelectedGpuIndex : null;
        public long? SelectedGpuLuid => IsGpuReady ? _devices.SelectedGpuLuid : null;
        public bool IsGpuReady => _initialized && _devices.IsGpuReady;
        public bool IsNpuReady => _initialized && VerifiedNpu != null;

#else
        // The portable worker has no Windows adapter inventory or certified EP catalog.
        internal bool CanContinueCalibration(TimeSpan delay) => false;
        public int? SelectedGpuIndex => null;
        public long? SelectedGpuLuid => null;
        public bool IsGpuReady => false;
        public bool IsNpuReady => false;
#endif

        internal Task<HardwareCapabilitiesDto> QualifyOnnxAsync(HardwareCapabilitiesDto offer, CancellationToken ct,
            bool resume = false)
        {
            ct.ThrowIfCancellationRequested();
#if WINDOWS
            var previous = resume ? CurrentCalibration : null;
            _calibration = null;
            if (offer is { Engines.OnnxInference: true, CpuEstimatedTops: > 0 })
                return Task.Run(() => MeasureOnnx(offer, previous, ct), ct);
#endif
            return Task.FromResult(offer);
        }

#if WINDOWS
        private HardwareCapabilitiesDto MeasureOnnx(HardwareCapabilitiesDto offer, ProviderCalibration? previous,
            CancellationToken ct)
        {
            var engines = offer.Engines!;
            bool allowed = offer.AutomaticOnnx && engines.AcceleratorsAllowed == true;
            var gpu = allowed && engines.GpuVerified && offer.GpuEstimatedTops > 0 ? _devices.ActiveGpu : null;
            var npu = allowed && offer.NpuVerified && offer.NpuEstimatedTops > 0 &&
                VerifiedNpu is { Floating: true } proof ? proof.Device : null;
            OnnxTimingsDto? measurements = null;
            TrainingRegionTimingsDto? training = null;
            IncompleteProbes? remaining = null;
            int threads = settings.SharingThreads;
            const long minimum = 8L << 20;
            long memory = Math.Min(offer.AvailableRamBytes, settings.SharingMemoryBytes);
            if (memory >= minimum)
            {
                try
                {
                    // A fixed small allowance keeps the same upper bound for these
                    // synthetic probes even when an idle refresh reports more memory.
                    bool useGpu = gpu != null && offer.AvailableVideoMemoryBytes >= minimum &&
                        WindowsAdapter.Read(gpu)?.AvailableGb * 1073741824d >= minimum;
                    var device = npu?.Resolve();
                    bool train = (useGpu || device != null) && offer.LogicalRegionPhases &&
                        engines.OnnxTraining && !engines.PortableRegions;
                    RegionCalibration.Qualification probes;
                    if (previous?.Remaining is { } pending && previous.Threads == threads &&
                        ReferenceEquals(previous.Gpu, gpu) && ReferenceEquals(previous.Npu, npu) &&
                        pending.Gpu == useGpu && pending.Npu == (device != null) && pending.Training == train)
                    {
                        probes = pending.Probes;
                    }
                    else
                    {
                        var devices = new List<RegionHardware>(3)
                        {
                            new(OrtRegionBackend.Cpu(Math.Clamp(threads, 1, Environment.ProcessorCount)), minimum)
                        };
                        if (useGpu) devices.Add(new(OrtRegionBackend.DirectML(gpu!.Index), minimum));
                        if (device != null) devices.Add(new(OrtRegionBackend.Npu(device), minimum));
                        probes = new(devices, new(null, allowed), train);
                    }

                    var sample = probes.Advance(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), ct);
                    measurements = sample.Inference;
                    training = sample.Training?.Timings;
                    if (probes.Pending)
                        remaining = new(probes, useGpu, device != null, train, Stopwatch.GetTimestamp());
                }
                catch (Exception error) when (error is OnnxRuntimeException or DllNotFoundException or
                    EntryPointNotFoundException or NotSupportedException or RegionUnavailableException)
                {
                    Debug.WriteLine($"ONNX calibration unavailable ({error.GetType().Name}).");
                }
            }

            ct.ThrowIfCancellationRequested();
            // The profile is also checked by the owner immediately before publication.
            if (threads != settings.SharingThreads || gpu != null && !ReferenceEquals(gpu, _devices.ActiveGpu) ||
                npu != null && !ReferenceEquals(npu, _devices.ActiveNpu))
                throw new InvalidOperationException("The processor configuration changed during calibration.");
            if (gpu != null || npu != null)
                _calibration = new(new(offer.CpuEstimatedTops.GetValueOrDefault() * 1000,
                    gpu == null ? 0 : offer.GpuEstimatedTops.GetValueOrDefault() * 1000,
                    npu == null ? 0 : offer.NpuEstimatedTops.GetValueOrDefault() * 1000,
                    Measurements: measurements), gpu, npu, training, threads, remaining);
            return offer with { Engines = engines with { OnnxTimings = measurements, TrainingTimings = training } };
        }
#endif

        public async Task<OnnxInferenceResult> ExecuteOnnxModelAsync(
            byte[] model,
            IReadOnlyList<NamedOnnxValue> inputs,
            CancellationToken cancellationToken = default,
            Guid? taskId = null,
            bool allowGpu = true,
            byte[]? verifiedHash = null,
            bool allowNpu = false,
            bool requireAccelerator = false,
            long memoryBudgetBytes = 0,
            AutomaticOnnxDto? automatic = null,
            RegionReuseDto? region = null,
            RegionPhase phase = RegionPhase.Inference)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((allowGpu || allowNpu) && !_initialized)
                await InitializeOnnxRuntimeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
#if WINDOWS || ISOLATE_ONNX
            var device = WorkerDevice.Cpu;
#if WINDOWS
            if (requireAccelerator && _initialized)
                await _devices.InitializeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            if (_initialized && automatic != null && !requireAccelerator)
                device = AutomaticDevice(automatic, memoryBudgetBytes);
            else if (_initialized && allowNpu && VerifiedNpu is { } proof)
                device = new(DeviceKind.Npu, requireAccelerator, Vendor: proof.Device.VendorId,
                    Hardware: proof.Device.DeviceId, Provider: proof.Device.Info.Provider)
                { QueryNpuPackages = proof.QueryPackages };
            else if (_initialized && !allowNpu && allowGpu && _devices.ActiveGpu is { } gpu)
                device = new(DeviceKind.Gpu, requireAccelerator, gpu.Index, gpu.Luid, gpu.VendorId);
            if (phase != RegionPhase.Inference)
                device = ForTraining(device, phase);
#else
            if (phase != RegionPhase.Inference) device = device with { Phase = phase };
#endif
            if (requireAccelerator && device.Kind == DeviceKind.Cpu)
                throw new NotSupportedException("The reserved accelerator is unavailable.");
            device = device with { Threads = settings.SharingThreads };
            var result = await _sessions.ExecuteAsync(model, inputs, taskId, verifiedHash, device, memoryBudgetBytes,
                cancellationToken, region)
                .ConfigureAwait(false);
#else
            // The portable non-Windows test host has no production worker. Still require the same admission checks.
            long budget = memoryBudgetBytes > 0 ? memoryBudgetBytes :
                (3L * settings.MaxArtifactMiB + 3L * settings.MaxInputMiB) * WindowsWorkerJob.MiB;
            var admission = new ExecutionAdmission(model, budget,
                checked(settings.MaxInputMiB * 1048576), cancellationToken, ExecutionAdmission.InstalledKernels);
            admission.RequirePhase(phase);
            if (admission.ManagedProgram != null)
            {
                if (requireAccelerator) throw new NotSupportedException("The assigned accelerator is unavailable.");
                var computed = admission.ExecuteManaged(inputs, phase, cancellationToken);
                RegionDiagnostics.Record(computed.Attempts);
                return computed;
            }
            admission.Verify(inputs, cancellationToken);
            var executable = admission.CommonModel ?? admission.Executable;
            if (!ReferenceEquals(model, executable)) verifiedHash = null;
            bool gpu = !allowNpu && allowGpu && IsGpuReady;
            bool npu = allowNpu && IsNpuReady;
            var trace = new InferenceTrace(admission.Steps);
            trace.Begin(new WorkerDevice(npu ? DeviceKind.Npu : gpu ? DeviceKind.Gpu : DeviceKind.Cpu, requireAccelerator));
            var result = (!gpu && !npu && !requireAccelerator
                ? admission.TryExecuteVectors(inputs, settings.SharingThreads, trace, cancellationToken) : null)
                ?? await _sessions.ExecuteAsync(executable, inputs, cancellationToken, taskId,
                gpu, verifiedHash, npu, requireAccelerator, trace)
                .ConfigureAwait(false);
            admission.VerifyOutputs(result.Outputs);
#endif
            if (phase != RegionPhase.Inference)
                result = result with { Attempts = Array.AsReadOnly(result.Attempts.Select(a => a with { Phase = phase }).ToArray()) };
            RegionDiagnostics.Record(result.Attempts);
            return result;
        }

        private readonly Training.TrainingWorkerPool _trainingPool = new(
            TimeSpan.FromSeconds(settings.SessionIdleSeconds), (long)settings.MaxSessionModelMiB * 1048576,
            TimeSpan.FromSeconds(settings.TransferSeconds), settings.MaxArtifactMiB * WindowsWorkerJob.MiB, () => settings.SharingMemoryBytes);

        internal (int Trainers, int Reducers, int Steps) TrainingStatistics => _trainingPool.Completed;

        internal void ReleaseRegion(Guid scope, DateTimeOffset expires)
        {
#if WINDOWS || ISOLATE_ONNX
            _sessions.ReleaseRegion(scope, expires);
#endif
        }

        public void ReleaseCachedSession()
        {
            _trainingPool.Release();
#if WINDOWS || ISOLATE_ONNX
            _sessions.Release(cancelActive: true);
#else
            _sessions.Release();
#endif
        }

        public void Dispose()
        {
            _trainingPool.Dispose();
            _sessions.Dispose();
            _initializationLock.Dispose();
        }

        public async Task<OnnxInferenceResult> ExecuteTrainingSessionAsync(
            byte[] trainingModel,
            byte[] optimizerModel,
            byte[] checkpoint,
            byte[] evalModel,
            IReadOnlyList<NamedOnnxValue> inputs,
            IReadOnlyList<NamedOnnxValue> targetOutputs,
            int epochs = 1,
            int batchSize = 0,
            int gradientAccumulationSteps = 1,
            int shardIndex = 0,
            int shardCount = 1,
            Func<int, CancellationToken, Task>? reportProgress = null,
            CancellationToken cancellationToken = default,
            decimal? learningRate = null,
            TrainingRoundDto? trainingRound = null,
            Func<string, CancellationToken, Task<byte[]>>? download = null)
        {
            _sessions.Release();
            var result = await Training.TrainingWorkerClient.TrainAsync(
                trainingModel, optimizerModel, checkpoint, evalModel, inputs, targetOutputs, epochs,
                batchSize, gradientAccumulationSteps, shardIndex, shardCount, learningRate,
                trainingRound, reportProgress, cancellationToken, _trainingPool, download).ConfigureAwait(false);
            return new OnnxInferenceResult(new OnnxInferenceOutput[]
            {
                new OnnxInferenceOutput("updated_weights", "byte[]", [result.Checkpoint.Length], result.Checkpoint),
                new OnnxInferenceOutput("training_steps", "int64", [1], new[] { result.Report.BatchCount }),
                new OnnxInferenceOutput("training_report", "json", null, result.Report)
            }) { ComputeSeconds = result.ComputeSeconds, WorkingBytes = result.WorkingBytes };
        }

        internal Task<Training.TrainingCheckpoint> ApplyGradientStepAsync(byte[] trainingModel, byte[] optimizerModel,
            byte[] checkpoint, byte[] basis, TrainingRoundDto round, decimal rate, string parameterSha256, double loss,
            IReadOnlyList<(string Name, long[] Dimensions, float[] Values)> gradients,
            Func<int, CancellationToken, Task>? progress, CancellationToken cancellationToken)
        {
            _sessions.Release();
            return Training.TrainingWorkerClient.ApplyStepAsync(trainingModel, optimizerModel, checkpoint,
                basis, round, rate, parameterSha256, loss, gradients, progress, cancellationToken, _trainingPool);
        }

        public Task<Training.TrainingCheckpoint> AggregateTrainingCheckpointsAsync(
            byte[] trainingModel, byte[] optimizerModel, SubtaskDto.ExecutionSpecDto spec,
            Func<string, CancellationToken, Task<byte[]>> download,
            CancellationToken cancellationToken = default,
            Func<int, CancellationToken, Task>? reportProgress = null)
        {
            _sessions.Release();
            return Training.TrainingWorkerClient.AggregateAsync(trainingModel, optimizerModel, spec, download,
                reportProgress, cancellationToken, _trainingPool);
        }

        public IReadOnlyList<NamedOnnxValue> SliceInferenceInputs(
            IReadOnlyList<NamedOnnxValue> inputs, int shardIndex, int shardCount,
            IReadOnlyList<string>? names = null) =>
            InferenceTensors.Slice(inputs, shardIndex, shardCount, names);

        public async Task<bool> InitializeOnnxRuntimeAsync()
        {
            if (_initialized) return true;
            await _initializationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_initialized) return true;
                bool cpu = await Task.Run(() => OrtEnv.Instance().GetAvailableProviders()
                    .Contains("CPUExecutionProvider", StringComparer.Ordinal)).ConfigureAwait(false);
#if WINDOWS
                if (cpu) await _devices.PrepareForDisplayAsync().ConfigureAwait(false);
#endif
                _initialized = cpu;
                return _initialized;
            }
            catch (Exception error) when (InferenceDevices.IsDeviceError(error) || error is TypeInitializationException)
            {
                Debug.WriteLine($"ONNX runtime unavailable ({error.GetType().Name}).");
                return false;
            }
            finally
            {
                _initializationLock.Release();
            }
        }
    }
}
