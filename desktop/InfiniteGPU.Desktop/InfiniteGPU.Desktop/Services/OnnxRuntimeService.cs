using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services
{
    public sealed class OnnxRuntimeService(ExecutionSettings settings) : IDisposable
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
        private readonly AcceleratorSelection _devices = AcceleratorSelection.For(settings);
        public int? SelectedGpuIndex => IsGpuReady ? _devices.SelectedGpuIndex : null;
        public long? SelectedGpuLuid => IsGpuReady ? _devices.SelectedGpuLuid : null;
        public bool IsGpuReady => _initialized && _devices.IsGpuReady;
        public bool IsNpuReady => _initialized && _devices.IsNpuReady;

#else
        // The portable worker has no Windows adapter inventory or certified EP catalog.
        public int? SelectedGpuIndex => null;
        public long? SelectedGpuLuid => null;
        public bool IsGpuReady => false;
        public bool IsNpuReady => false;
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
            long memoryBudgetBytes = 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((allowGpu || allowNpu) && !_initialized)
                await InitializeOnnxRuntimeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
#if WINDOWS || ISOLATE_ONNX
            var device = WorkerDevice.Cpu;
#if WINDOWS
            if (requireAccelerator && _initialized)
                await _devices.InitializeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            if (_initialized && allowNpu && _devices.ActiveNpu is { } npu)
                device = new(DeviceKind.Npu, requireAccelerator, Vendor: npu.VendorId,
                    Hardware: npu.DeviceId, Provider: npu.Info.Provider);
            else if (_initialized && !allowNpu && allowGpu && _devices.ActiveGpu is { } gpu)
                device = new(DeviceKind.Gpu, requireAccelerator, gpu.Index, gpu.Luid, gpu.VendorId);
#endif
            if (requireAccelerator && device.Kind == DeviceKind.Cpu)
                throw new NotSupportedException("The reserved accelerator is unavailable.");
            device = device with { Threads = settings.SharingThreads };
            return await _sessions.ExecuteAsync(model, inputs, taskId, verifiedHash, device, memoryBudgetBytes, cancellationToken)
                .ConfigureAwait(false);
#else
            // The portable non-Windows test host has no production worker. Still require the same admission checks.
            long budget = memoryBudgetBytes > 0 ? memoryBudgetBytes :
                (3L * settings.MaxArtifactMiB + 3L * settings.MaxInputMiB) * WindowsWorkerJob.MiB;
            var admission = new Partitioning.ExecutionAdmission(model, budget,
                checked(settings.MaxInputMiB * 1048576), cancellationToken);
            admission.Verify(inputs, cancellationToken);
            if (!ReferenceEquals(model, admission.Executable)) verifiedHash = null;
            var result = await _sessions.ExecuteAsync(admission.Executable, inputs, cancellationToken, taskId,
                !allowNpu && allowGpu && IsGpuReady, verifiedHash, allowNpu && IsNpuReady, requireAccelerator)
                .ConfigureAwait(false);
            admission.VerifyOutputs(result.Outputs);
            return result;
#endif
        }

        private readonly Training.TrainingWorkerPool _trainingPool = new(
            TimeSpan.FromSeconds(settings.SessionIdleSeconds), (long)settings.MaxSessionModelMiB * 1048576,
            TimeSpan.FromSeconds(settings.TransferSeconds), settings.MaxArtifactMiB * WindowsWorkerJob.MiB, () => settings.SharingMemoryBytes);

        internal (int Trainers, int Reducers, int Steps) TrainingStatistics => _trainingPool.Completed;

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

        public ExecutionProviderDevice GetExecutionProvider() =>
            IsGpuReady ? ExecutionProviderDevice.Gpu : IsNpuReady ? ExecutionProviderDevice.Npu : ExecutionProviderDevice.Cpu;
    }
}
