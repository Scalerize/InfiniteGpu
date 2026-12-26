using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Constants;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Compute.Hub;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;
using TypedSignalR.Client;
using TaskStatus = InfiniteGPU.Contracts.Models.TaskStatus;
using TaskType = InfiniteGPU.Contracts.Models.TaskType;

namespace InfiniteGPU.Desktop.Services
{
    public sealed partial class BackgroundWorkService : IAsyncDisposable
    {
        private readonly ExecutionSettings _settings;
        private readonly ArtifactClient _artifacts;
        private static readonly TimeSpan ConnectionStatePollInterval = TimeSpan.FromSeconds(20);

        private static readonly JsonSerializerOptions SerializerOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false
        };

        private readonly DeviceIdentifierService _deviceIdentifierService;
        private readonly OnnxRuntimeService _onnxRuntimeService;
        private readonly OnnxParsingService _onnxParsingService;
        private readonly OnnxPartitionerService _onnxPartitionerService;
        private readonly OnnxModelCompilerService _onnxModelCompilerService;
        private readonly HardwareMetricsService _hardwareMetricsService;
        private readonly TransferMetrics _transfers;
        private const int PublicJob = 1, PersonalJob = 2;
        private int _executing;
        private readonly ModelCacheService _modelCacheService;
        private readonly LanguageNodeClient _language;
        private readonly TelemetryService _telemetryService;
        private readonly HttpClient _httpClient;
        private readonly InputParsingService _inputParsingService;
        private readonly OutputParsingService _outputParsingService;
        private string? _deviceIdentifier;
        private readonly object _syncRoot = new();

        private CancellationTokenSource? _cts;
        private Task? _connectionLoopTask;
        private Task? _workerLoopTask;
        private Channel<ExecutionQueueItem>? _workChannel;
        private HubConnection? _hubConnection;
        private IDisposable? _hubConnectionDisposable;
        private string? _authToken;
        private readonly SemaphoreSlim _transition = new(1, 1);
        private readonly SharingSession _sharing = new();
        internal SharingSnapshot SharingStatus => _sharing.Read(DateTimeOffset.UtcNow);
        public bool IsSharingEnabled => SharingStatus.Enabled;
        internal Task<bool> KeepInTrayAsync(CancellationToken token) => _sharing.KeepInTrayAsync(_transition, token);
        public bool IsConnected { get { lock (_syncRoot) return _hubConnection?.State == HubConnectionState.Connected; } }

        public BackgroundWorkService(DeviceIdentifierService deviceIdentifierService, ExecutionSettings settings,
            OnnxRuntimeService onnxRuntimeService, ArtifactClient artifacts, LanguageNodeClient language,
            HttpClient httpClient,
            InputParsingService inputParsingService,
            OutputParsingService outputParsingService,
            OnnxParsingService onnxParsingService,
            OnnxPartitionerService onnxPartitionerService,
            OnnxModelCompilerService onnxModelCompilerService,
            HardwareMetricsService hardwareMetricsService,
            TransferMetrics transfers,
            ModelCacheService modelCacheService,
            TelemetryService telemetryService)
        {
            _settings = settings;
            _transfers = transfers;
            _artifacts = artifacts;
            _language = language;
            _deviceIdentifierService = deviceIdentifierService ??
                                       throw new ArgumentNullException(nameof(deviceIdentifierService));
            _onnxRuntimeService = onnxRuntimeService ?? throw new ArgumentNullException(nameof(onnxRuntimeService));
            _inputParsingService = inputParsingService ?? throw new ArgumentNullException(nameof(inputParsingService));
            _outputParsingService =
                outputParsingService ?? throw new ArgumentNullException(nameof(outputParsingService));
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _onnxParsingService = onnxParsingService ?? throw new ArgumentNullException(nameof(onnxParsingService));
            _onnxPartitionerService =
                onnxPartitionerService ?? throw new ArgumentNullException(nameof(onnxPartitionerService));
            _onnxModelCompilerService = onnxModelCompilerService ?? throw new ArgumentNullException(nameof(onnxModelCompilerService));
            _hardwareMetricsService =
                hardwareMetricsService ?? throw new ArgumentNullException(nameof(hardwareMetricsService));
            _modelCacheService = modelCacheService ?? throw new ArgumentNullException(nameof(modelCacheService));
            _telemetryService = telemetryService ?? throw new ArgumentNullException(nameof(telemetryService));
            _modelCacheService.Initialize();
        }

        private void StartWorkers(bool waitForCapacity)
        {
            lock (_syncRoot)
            {
                if (_cts is not null)
                {
                    return;
                }

                _cts = new CancellationTokenSource();
                _workChannel = Channel.CreateBounded<ExecutionQueueItem>(new BoundedChannelOptions(1)
                {
                    SingleReader = true,
                    SingleWriter = false,
                    FullMode = BoundedChannelFullMode.Wait
                });

                var token = _cts.Token;
                _connectionLoopTask = Task.Run(() => RunConnectionLoopAsync(waitForCapacity, token), token);
                _workerLoopTask = Task.Run(() => RunWorkerLoopAsync(token), token);
            }
        }

        public async Task StopAsync()
        {
            await _transition.WaitAsync().ConfigureAwait(false);
            try
            {
                _sharing.Pause();
                await StopWorkersAsync().ConfigureAwait(false);
            }
            finally { _transition.Release(); }
        }

        internal async Task<bool> TryPauseForUpdateAsync()
        {
            await _transition.WaitAsync().ConfigureAwait(false);
            try
            {
                // Reserve the execution slot before disconnecting. An in-progress task always wins.
                if (Interlocked.CompareExchange(ref _executing, -1, 0) != 0) return false;
                try
                {
                    _sharing.Pause();
                    await StopWorkersAsync().ConfigureAwait(false);
                    return true;
                }
                finally { Volatile.Write(ref _executing, 0); }
            }
            finally { _transition.Release(); }
        }

        private async Task StopWorkersAsync()
        {
            CancellationTokenSource? cts;
            Task? connectionTask;
            Task? workerTask;
            Channel<ExecutionQueueItem>? channel;

            lock (_syncRoot)
            {
                cts = _cts;
                if (cts is null)
                {
                    return;
                }

                connectionTask = _connectionLoopTask;
                workerTask = _workerLoopTask;
                channel = _workChannel;

                _cts = null;
                _connectionLoopTask = null;
                _workerLoopTask = null;
                _workChannel = null;
            }

            channel?.Writer.TryComplete();
            cts.Cancel();

            if (workerTask is not null)
            {
                try
                {
                    await workerTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown.
                }
            }

            if (connectionTask is not null)
            {
                try
                {
                    await connectionTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected during shutdown.
                }
            }

            await DisposeHubConnectionAsync().ConfigureAwait(false);
            cts.Dispose();
        }

        public async Task UpdateAuthTokenAsync(string? token)
        {
            var next = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
            await _transition.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_sharing.IdentityReceived && string.Equals(_authToken, next, StringComparison.Ordinal) &&
                    (next == null || _preferencesFile != null)) return;
                _sharing.OnIdentityChanged(next != null);
                await StopWorkersAsync().ConfigureAwait(false);
                Volatile.Write(ref _authToken, next);
                _preferencesFile = null;
                _preferences = new();
                if (next != null) await RestoreSharingAsync(next).ConfigureAwait(false);
            }
            finally { _transition.Release(); }
        }

        internal Task<Uri> ResolveDownloadAsync(Updates.ArtifactDownload file, CancellationToken ct)
        {
            var token = Volatile.Read(ref _authToken);
            return file.ResolveAsync(_httpClient, token ?? string.Empty, _settings.StorageHost, ct);
        }

        public ValueTask DisposeAsync() => new(StopAsync());

        private async Task RunConnectionLoopAsync(bool waitForCapacity, CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var token = Volatile.Read(ref _authToken);
                if (string.IsNullOrWhiteSpace(token) || !SharingAccountReady) return;

                if (string.IsNullOrWhiteSpace(_deviceIdentifier))
                {
                    _deviceIdentifier = await _deviceIdentifierService.GetOrCreateIdentifierAsync(cancellationToken)
                        .ConfigureAwait(false);
                }

                HubConnection? connection = null;
                Task? closedTask = null;

                try
                {
                    // Both personal and public requests respect this PC's resource limits.
                    if (waitForCapacity)
                    {
                        while (!TryApplySharingLimits(_preferences))
                            await Task.Delay(ConnectionStatePollInterval, cancellationToken).ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        waitForCapacity = false;
                    }

                    connection = BuildHubConnection(token, _deviceIdentifier!);

                    // Strongly typed registration
                    _hubConnectionDisposable = connection.Register<ITaskHubClient>(new TaskHubClientSubscriber(this));

                    var closedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    closedTask = closedTcs.Task;

                    connection.Closed += error =>
                    {
                        if (error is not null)
                        {
                            Debug.WriteLine($"[BackgroundWorkService] Hub connection closed with error: {error}");
                        }

                        closedTcs.TrySetResult();
                        return Task.CompletedTask;
                    };

                    await connection.StartAsync(cancellationToken).ConfigureAwait(false);

                    lock (_syncRoot)
                    {
                        _hubConnection = connection;
                    }

                    var snapshot = await _hardwareMetricsService.CollectAsync(cancellationToken).ConfigureAwait(false);
                    var cpuInfo = snapshot.Cpu;
                    var gpuInfo = snapshot.Gpu;
                    var npuInfo = snapshot.Npu;
                    var memoryInfo = snapshot.Memory;
                    var storageInfo = snapshot.Storage;
                    var networkInfo = snapshot.Network;

                    bool gpuReady = _preferences.Accelerators && _onnxRuntimeService.IsGpuReady && gpuInfo.Gflops > 0 && gpuInfo.AvailableGb > 0 &&
                        gpuInfo.AdapterLuid.HasValue && gpuInfo.AdapterLuid == _onnxRuntimeService.SelectedGpuLuid;
                    _language.ConfigureAdapter(gpuReady ? gpuInfo.AdapterLuid : null,
                        GigabytesToBytes(gpuInfo.AvailableGb), cpuInfo.Gflops, gpuInfo.Gflops);
                    // A quantized-only NPU can execute QDQ with no FP32 throughput to report.
                    bool npuReady = _preferences.Accelerators && _onnxRuntimeService.IsNpuReady && npuInfo != null;
                    var hardwareCapabilities = new HardwareCapabilitiesDto
                    {
                        Measurements = snapshot.Measurements(_preferences.Accelerators),
                        ProtocolVersion = HardwareCapabilitiesDto.TensorProtocol,
                        MinimumGrossHourly = _preferences.MinimumGrossHourly,
                        SupportsPipelines = AppContainerWorker.PipelinesAvailable,
                        DirectActivations = AppContainerWorker.PipelinesAvailable && DirectActivationsEnabled,
                        DirectLanguage = _language.Enabled && DirectActivationsEnabled,
                        PipelineRuntime = AppContainerWorker.PipelinesAvailable ? Compute.Hub.PipelineBundle.Runtime : null,
                        SupportsLanguage = _language.Enabled,
                        LanguageMemoryBytes = _language.MemoryBytes,
                        LanguageCacheBytes = _language.CacheBytes,
                        MemoryBandwidthGBps = _language.Enabled ? _language.BandwidthGBps : null,
                        CpuEstimatedTops = cpuInfo.Gflops / 1000,
                        GpuEstimatedTops = gpuReady ? gpuInfo.Gflops / 1000 : null,
                        NpuEstimatedTops = npuReady ? npuInfo!.Gflops / 1000 : null,
                        CpuCoreCount = Math.Min(cpuInfo.Cores, _settings.SharingThreads),
                        TotalRamBytes = GigabytesToBytes(memoryInfo?.TotalGb),
                        AvailableRamBytes = SharedMemory(memoryInfo?.AvailableGb),
                        GpuName = gpuReady ? gpuInfo.Name : null,
                        GpuVendor = gpuReady ? gpuInfo.Vendor : null,
                        TotalVideoMemoryBytes = gpuReady ? GigabytesToBytes(gpuInfo.BudgetGb) : 0,
                        AvailableVideoMemoryBytes = gpuReady ? GigabytesToBytes(gpuInfo.AvailableGb) : 0,
                        NpuName = npuReady ? npuInfo!.Name : null,
                        NpuVerified = npuReady,
                        TotalDiskBytes = GigabytesToBytes(storageInfo?.TotalGb),
                        AvailableDiskBytes = SharedDisk(storageInfo?.FreeGb),
                        NetworkDownloadMbps = networkInfo?.DownlinkMbps,
                        NetworkUploadMbps = networkInfo?.UplinkMbps,
                        NetworkLatencyMs = networkInfo?.LatencyMs,
                        ExecutionProvider = gpuReady ? "gpu" : npuReady ? "npu" : "cpu",
                        MaxConcurrentTasks = 1,
                        ActiveTaskCount = 0,
                        MeasuredAtUtc = DateTime.UtcNow
                    };

                    var taskHub = connection.CreateHubProxy<ITaskHub>();
                    if (IsSharingEnabled)
                        await taskHub.JoinAvailableTasks(string.Empty, "Provider", hardwareCapabilities);
                    else
                        await taskHub.JoinPersonalTasks(hardwareCapabilities);

                    // Report cached models to backend for priority dispatch
                    // Report an empty cache as well. A previous run might have been evicted locally.
                    await taskHub.ReportCachedModels(CurrentModels(cancellationToken));
                    long lastReport = Stopwatch.GetTimestamp();
                    long transferVersion = _transfers.Read().Revision;
                    long modelVersion = _modelCacheService.Revision;

                    while (!cancellationToken.IsCancellationRequested)
                    {
                        var completed = await Task
                            .WhenAny(closedTask, Task.Delay(ConnectionStatePollInterval, cancellationToken))
                            .ConfigureAwait(false);
                        if (completed == closedTask)
                        {
                            break;
                        }
                        cancellationToken.ThrowIfCancellationRequested();
                        // Do not subtract the current job's allocations twice when the server also reserves them.
                        if (Volatile.Read(ref _executing) != 0) continue;
                        if (_modelCacheService.Revision != modelVersion)
                        {
                            modelVersion = _modelCacheService.Revision;
                            await taskHub.ReportCachedModels(CurrentModels(cancellationToken));
                        }
                        var latest = _transfers.Read();
                        if (latest.Revision == transferVersion && Stopwatch.GetElapsedTime(lastReport).TotalMinutes < 2)
                            continue;
                        var current = await _hardwareMetricsService.CollectAsync(cancellationToken).ConfigureAwait(false);
                        if (Volatile.Read(ref _executing) != 0) continue;
                        await taskHub.ReportCapacity(new AvailableCapacityDto(
                            SharedMemory(current.Memory.AvailableGb), gpuReady ? GigabytesToBytes(current.Gpu.AvailableGb) : 0,
                            SharedDisk(current.Storage.FreeGb), current.Network.DownlinkMbps,
                            current.Network.UplinkMbps, current.Network.LatencyMs)
                        {
                            Measurements = current.Measurements(_preferences.Accelerators)
                        });
                        transferVersion = latest.Revision;
                        lastReport = Stopwatch.GetTimestamp();
                    }
                }
                catch (OperationCanceledException)
                {
                    // Shutdown requested.
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[BackgroundWorkService] Hub connection error: {ex}");
                    _telemetryService.TrackException(ex, new Dictionary<string, string>
                    {
                        ["context"] = "RunConnectionLoopAsync",
                        ["detail"] = "Hub connection error"
                    });
                    await Task.Delay(TimeSpan.FromSeconds(_settings.RetrySeconds), cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _hubConnectionDisposable?.Dispose();
                    _hubConnectionDisposable = null;
                    _onnxRuntimeService.ReleaseCachedSession();

                    if (connection is not null)
                    {
                        try
                        {
                            if (connection.State != HubConnectionState.Disconnected)
                            {
                                await connection.StopAsync().ConfigureAwait(false);
                            }
                        }
                        catch (Exception stopEx)
                        {
                            Debug.WriteLine($"[BackgroundWorkService] Error stopping hub connection: {stopEx}");
                            _telemetryService.TrackException(stopEx, new Dictionary<string, string>
                            {
                                ["context"] = "RunConnectionLoopAsync.Finally",
                                ["detail"] = "Error stopping hub connection"
                            });
                        }

                        try
                        {
                            await connection.DisposeAsync().ConfigureAwait(false);
                        }
                        catch (Exception disposeEx)
                        {
                            Debug.WriteLine($"[BackgroundWorkService] Error disposing hub connection: {disposeEx}");
                            _telemetryService.TrackException(disposeEx, new Dictionary<string, string>
                            {
                                ["context"] = "RunConnectionLoopAsync.Finally",
                                ["detail"] = "Error disposing hub connection"
                            });
                        }

                        lock (_syncRoot)
                        {
                            if (ReferenceEquals(_hubConnection, connection))
                            {
                                _hubConnection = null;
                            }
                        }
                    }
                }
            }
        }

        private async Task RunWorkerLoopAsync(CancellationToken cancellationToken)
        {
            var channel = _workChannel;
            if (channel is null)
            {
                return;
            }

            var reader = channel.Reader;

            try
            {
                while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var item))
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (!_sharing.Accepts(item.Payload.Personal)) continue;
                        var kind = item.Payload.Personal ? PersonalJob : PublicJob;
                        if (Interlocked.CompareExchange(ref _executing, kind, 0) != 0) return;
                        try
                        {
                            await ProcessExecutionRequestAsync(item.Payload, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (OperationCanceledException)
                        {
                            // The lease was revoked. Keep the worker alive for the next assignment.
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[BackgroundWorkService] Failed processing execution request: {ex}");
                            _telemetryService.TrackException(ex, new Dictionary<string, string>
                            {
                                ["context"] = "RunWorkerLoopAsync",
                                ["detail"] = "Failed processing execution request"
                            });
                        }
                        finally { Volatile.Write(ref _executing, 0); }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Graceful shutdown.
            }
        }

        // Implementation of ITaskHubClient logic delegator
        private Task HandleExecutionRequestedAsync(ExecutionRequestedDto? payload)
        {
            if (payload?.Subtask is null || !_sharing.Accepts(payload.Personal))
            {
                return Task.CompletedTask;
            }

            var channel = _workChannel;
            if (channel is null)
            {
                return Task.CompletedTask;
            }

            var writer = channel.Writer;
            var item = new ExecutionQueueItem(payload);

            if (writer.TryWrite(item))
            {
                return Task.CompletedTask;
            }

            var token = _cts?.Token ?? CancellationToken.None;
            return writer.WriteAsync(item, token).AsTask();
        }

        private async Task ProcessExecutionRequestAsync(ExecutionRequestedDto payload,
            CancellationToken cancellationToken)
        {
            var subtask = payload.Subtask;
            var authToken = Volatile.Read(ref _authToken);
            if (authToken == null)
                return;

            var connection = await WaitForActiveConnectionAsync(cancellationToken);
            if (payload.LeaseId == Guid.Empty)
                throw new InvalidOperationException("The scheduler did not grant a lease.");
            using var lease = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cancellationToken = lease.Token;
            var taskHub = connection.CreateHubProxy<ITaskHub>(cancellationToken);
            await taskHub.ReportLeaseProgress(subtask.Id, payload.LeaseId, 5);
            await using var heartbeat = new ExecutionHeartbeat(taskHub, subtask.Id, payload.LeaseId, lease,
                TimeSpan.FromSeconds(_settings.HeartbeatSeconds));
            try
            {
                if (subtask.ExecutionSpec?.RunMode == "pipeline")
                {
                    _onnxRuntimeService.ReleaseCachedSession();
                    var result = await ExecutePipelineAsync(payload, taskHub, authToken, heartbeat, cancellationToken)
                        .ConfigureAwait(false);
                    if (result != null) await taskHub.SubmitResult(result);
                    _sharing.Record(DateTimeOffset.UtcNow);
                    return;
                }
                if (subtask.ExecutionSpec is { RunMode: "language-stage", Language: not null })
                {
                    try
                    {
                        await _language.RunAsync(payload, authToken, heartbeat.ReportAsync, cancellationToken).ConfigureAwait(false);
                        _sharing.Record(DateTimeOffset.UtcNow);
                    }
                    finally
                    {
                        // A failed job may already have evicted a shard to make room for new weights.
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            try { await taskHub.ReportCachedModels(CurrentModels(cancellationToken)); }
                            catch (Exception) { /* Affinity is a hint, independent of job settlement. */ }
                        }
                    }
                    return;
                }
                OnnxInferenceResult inferenceResult;

                if (string.Equals(subtask.ExecutionSpec?.RunMode, "compile", StringComparison.OrdinalIgnoreCase))
                {
                    var compilation = await CompileAndSubmitPlanAsync(subtask, payload.LeaseId, payload.CompilerCapacities, authToken, cancellationToken).ConfigureAwait(false);
                    await taskHub.SubmitResult(new SubmitResultDto
                    {
                        SubtaskId = subtask.Id,
                        LeaseId = payload.LeaseId,
                        CompletedAtUtc = DateTimeOffset.UtcNow,
                        Metrics = new ExecutionMetricsDto
                        {
                            DurationSeconds = compilation.Seconds, ComputeSeconds = compilation.Seconds,
                            Device = "compiler-cpu",
                            WorkingBytes = Math.Min(compilation.Bytes, subtask.ResourceRequirements?.RamBytes ?? 0)
                        },
                        Outputs = Array.Empty<object>()
                    });
                    return;
                }

                if (string.Equals(subtask.ExecutionSpec?.RunMode, "training-aggregate", StringComparison.OrdinalIgnoreCase))
                {
                    var trainingModel = await DownloadModelAsync(subtask.ExecutionSpec!.OnnxModelUrl!, cancellationToken);
                    var optimizerModel = await DownloadModelAsync(subtask.ExecutionSpec.OptimizerModelUrl!, cancellationToken);
                    var aggregate = await _onnxRuntimeService.AggregateTrainingCheckpointsAsync(
                        trainingModel, optimizerModel, subtask.ExecutionSpec, DownloadModelAsync, cancellationToken, heartbeat.ReportAsync);
                    var artifact = await UploadCheckpointAsync(subtask, aggregate.Checkpoint, aggregate.Report,
                        authToken, "aggregate", cancellationToken);
                    await taskHub.SubmitResult(new SubmitResultDto
                    {
                        SubtaskId = subtask.Id,
                        LeaseId = payload.LeaseId,
                        CompletedAtUtc = DateTimeOffset.UtcNow,
                        Metrics = new ExecutionMetricsDto
                        {
                            DurationSeconds = aggregate.ComputeSeconds, ComputeSeconds = aggregate.ComputeSeconds,
                            WorkingBytes = Math.Min(aggregate.WorkingBytes, subtask.ResourceRequirements?.RamBytes ?? 0), Device = "cpu"
                        },
                        Outputs = new[] { artifact }
                    });
                    return;
                }

                // subtask.TaskType is available directly on SubtaskDto
                bool isTraining = subtask.TaskType == TaskType.Train;
                if (isTraining && (string.IsNullOrWhiteSpace(subtask.ExecutionSpec?.OptimizerModelUrl) ||
                    string.IsNullOrWhiteSpace(subtask.ExecutionSpec.CheckpointUrl)))
                    throw new InvalidDataException("Incomplete training configuration.");

                if (isTraining)
                {
                    var trainingModelBytes =
                        await DownloadModelAsync(subtask.ExecutionSpec!.OnnxModelUrl!, cancellationToken);
                    var optimizerModelBytes =
                        await DownloadModelAsync(subtask.ExecutionSpec!.OptimizerModelUrl!, cancellationToken);
                    var checkpointBytes =
                        await DownloadModelAsync(subtask.ExecutionSpec!.CheckpointUrl!, cancellationToken);
                    var evalModelBytes = string.IsNullOrWhiteSpace(subtask.ExecutionSpec!.EvalModelUrl)
                        ? Array.Empty<byte>()
                        : await DownloadModelAsync(subtask.ExecutionSpec.EvalModelUrl, cancellationToken);

                    var inputs =
                        await _inputParsingService.BuildNamedInputsAsync(subtask.ParametersJson, cancellationToken, authToken);
                    var outputs =
                        await _inputParsingService.BuildNamedOutputsAsync(subtask.ParametersJson, cancellationToken, authToken);

                    inferenceResult = await _onnxRuntimeService.ExecuteTrainingSessionAsync(
                        trainingModelBytes,
                        optimizerModelBytes,
                        checkpointBytes,
                        evalModelBytes,
                        inputs,
                        outputs,
                        epochs: subtask.ExecutionSpec.TrainConfig?.Epochs ?? 1,
                        batchSize: subtask.ExecutionSpec.TrainConfig?.BatchSize ?? 0,
                        gradientAccumulationSteps: subtask.ExecutionSpec.TrainConfig?.GradientAccumulationSteps ?? 1,
                        shardIndex: subtask.ExecutionSpec.Shard?.Index ?? 0,
                        shardCount: subtask.ExecutionSpec.Shard?.Count ?? 1,
                        reportProgress: heartbeat.ReportAsync,
                        learningRate: subtask.ExecutionSpec.TrainConfig?.LearningRate,
                        trainingRound: subtask.ExecutionSpec.TrainingRound,
                        download: DownloadModelAsync,
                        cancellationToken: cancellationToken);
                }
                else
                {
                    var modelUrl = subtask.OnnxModel?.ReadUri ?? subtask.ExecutionSpec?.OnnxModelUrl ?? string.Empty;
                    
                    var verified = subtask.ExecutionSpec?.Compilation is { Package: not null } external
                        ? await LoadPinnedStageAsync(modelUrl, subtask.ExecutionSpec.ExpectedModelSha256, external,
                            payload.GraphBytes, authToken, cancellationToken)
                        : await _modelCacheService.GetOrFetchAsync(modelUrl,
                            subtask.ExecutionSpec?.ExpectedModelSha256, FetchModelAsync, cancellationToken);
                    var modelBytes = verified.Bytes;
                    var verifiedHash = verified.Hash;

                    var inputs = await _inputParsingService.BuildNamedInputsAsync(
                        subtask.ParametersJson, cancellationToken, authToken, modelBytes);

                    if (subtask.ExecutionSpec is { SliceInputs: true, Shard.Count: > 1 } spec)
                    {
                        var selected = spec.SliceInputNames.Count == 0 ? inputs :
                            inputs.Where(v => spec.SliceInputNames.Contains(v.Name, StringComparer.Ordinal)).ToList();
                        var sliced = _onnxRuntimeService.SliceInferenceInputs(selected, spec.Shard.Index, spec.Shard.Count)
                            .ToDictionary(v => v.Name, StringComparer.Ordinal);
                        inputs = inputs.Select(v => sliced.GetValueOrDefault(v.Name, v)).ToList();
                    }

                    inferenceResult = await _onnxRuntimeService.ExecuteOnnxModelAsync(
                        modelBytes, inputs, cancellationToken, subtask.TaskId,
                        allowGpu: subtask.ResourceRequirements?.RequiresGpu == true, verifiedHash: verifiedHash,
                        allowNpu: subtask.ResourceRequirements?.RequiresNpu == true,
                        requireAccelerator: subtask.ResourceRequirements is { RequiresGpu: true } or { RequiresNpu: true },
                        memoryBudgetBytes: payload.GraphBytes ?? subtask.ResourceRequirements?.RamBytes ?? 0);
                    if (subtask.ResourceRequirements?.RequiresGpu == true && inferenceResult.Device != "gpu" ||
                        subtask.ResourceRequirements?.RequiresNpu == true && inferenceResult.Device != "npu")
                        throw new InvalidOperationException("The graph could not run on the reserved accelerator.");
                }

                List<object> processedOutputs;
                if (isTraining)
                {
                    var report = (TrainingCheckpointReportDto)inferenceResult.Outputs.Single(o => o.Name == "training_report").Data!;
                    var checkpoint = inferenceResult.Outputs.FirstOrDefault(output => output.Name == "updated_weights")?.Data as byte[]
                        ?? throw new InvalidOperationException("Training worker returned no checkpoint.");
                    processedOutputs = new List<object>
                    {
                        await UploadCheckpointAsync(subtask, checkpoint, report, authToken,
                            $"worker-{subtask.ExecutionSpec!.Shard?.Index ?? 0}", cancellationToken)
                    };
                }
                else
                {
                    processedOutputs = await _outputParsingService.ProcessOutputsAsync(
                        subtask.TaskId,
                        subtask.Id,
                        subtask.ParametersJson,
                        inferenceResult.Outputs,
                        authToken,
                        cancellationToken);
                }

                long working = Math.Min(inferenceResult.WorkingBytes, subtask.ResourceRequirements?.RamBytes ?? 0);

                var submitResult = new SubmitResultDto
                {
                    SubtaskId = subtask.Id,
                    LeaseId = payload.LeaseId,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                    Metrics = new ExecutionMetricsDto
                    {
                        DurationSeconds = inferenceResult.ComputeSeconds,
                        ComputeSeconds = inferenceResult.ComputeSeconds,
                        WorkingBytes = working,
                        AcceleratorBytes = Math.Min(inferenceResult.AcceleratorBytes, subtask.ResourceRequirements?.VideoMemoryBytes ?? 0),
                        Device = isTraining ? "cpu" : inferenceResult.Device,
                        MemoryGBytes = working / 1073741824d
                    },
                    Outputs = processedOutputs
                };

                await taskHub.SubmitResult(submitResult);
                _sharing.Record(DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _telemetryService.TrackException(new InvalidOperationException(ex.GetType().Name), new Dictionary<string, string>
                {
                    ["context"] = "ProcessExecutionRequestAsync",
                    ["detail"] = "Execution failed",
                    ["subtaskId"] = subtask.Id.ToString()
                });

                var failedResult = new FailedResultDto
                {
                    SubtaskId = subtask.Id,
                    LeaseId = payload.LeaseId,
                    FailedAtUtc = DateTimeOffset.UtcNow,
                    Error = ex switch
                    {
                        NotSupportedException => "Unsupported model, tensor type or partition boundary.",
                        InvalidDataException => "Invalid or incomplete model or tensor.",
                        HttpRequestException => "Could not transfer a required artifact.",
                        OperationCanceledException => "Artifact transfer timed out.",
                        OutOfMemoryException => "Insufficient device memory.",
                        _ => "Worker execution failed."
                    }
                };

                try
                {
                    await taskHub.FailedResult(failedResult);
                }
                catch (Exception submitEx)
                {
                    Debug.WriteLine($"[BackgroundWorkService] Failed to submit error payload: {submitEx}");
                    _telemetryService.TrackException(submitEx, new Dictionary<string, string>
                    {
                        ["context"] = "ProcessExecutionRequestAsync",
                        ["detail"] = "Failed to submit error payload",
                        ["subtaskId"] = subtask.Id.ToString()
                    });
                }
            }
        }

        private async Task<HubConnection> WaitForActiveConnectionAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                HubConnection? connection;
                lock (_syncRoot)
                {
                    connection = _hubConnection;
                }

                if (connection is { State: HubConnectionState.Connected })
                {
                    return connection;
                }

                await Task.Delay(ConnectionStatePollInterval, cancellationToken).ConfigureAwait(false);
            }

            throw new OperationCanceledException();
        }

        private Task<VerifiedModel> LoadPinnedStageAsync(string modelUrl, string? digest, OnnxCompilationDto spec,
            long? graphBytes, string auth, CancellationToken ct)
        {
            if (graphBytes == null || spec.MaxStageModelBytes > graphBytes / 2)
                throw new InvalidDataException("Stage exceeds its graph reservation.");
            return _modelCacheService.GetOrFetchAsync(modelUrl, digest, (url, token) =>
                _artifacts.DownloadGraphAsync(url, auth, OnnxEnvelope.MaxCompilationHeaderBytes, token), ct,
                async (bytes, token) =>
                {
                    using var hub = new HubClient();
                    var start = Stopwatch.GetTimestamp();
                    return await PinnedOnnxPackage.ExpandAsync(hub, spec, bytes, token,
                        count => _transfers.Record(false, count, Stopwatch.GetElapsedTime(start))).ConfigureAwait(false);
                }, spec.MaxStageModelBytes);
        }

        private async Task<(double Seconds, long Bytes)> CompileAndSubmitPlanAsync(SubtaskDto subtask, Guid leaseId,
            StageCapacityDto[]? capacities, string authToken, CancellationToken cancellationToken)
        {
            var modelUrl = subtask.OnnxModel?.ReadUri ?? subtask.ExecutionSpec?.OnnxModelUrl
                ?? throw new InvalidOperationException("The compiler subtask has no model URL.");
            if (subtask.ExecutionSpec?.Compilation is { } limits)
            {
                var resources = subtask.ResourceRequirements ?? throw new InvalidDataException("Missing compiler limits.");
                if (limits.Package is { } package)
                {
                    if (package.GraphBytes is <= 0 or > OnnxEnvelope.MaxCompilationHeaderBytes ||
                        package.GraphBytes > resources.DiskBytes ||
                        package.GraphBytes > OnnxMemory.CompilerWireLimit(resources.RamBytes, 0))
                        throw new InvalidDataException("Invalid graph reservation.");
                    var bytes = await _artifacts.DownloadGraphAsync(modelUrl, authToken,
                        (int)package.GraphBytes, cancellationToken).ConfigureAwait(false);
                    var start = Stopwatch.GetTimestamp();
                    string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    if (package.Digest != null && !digest.Equals(package.Digest, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Pinned graph digest mismatch.");
                    var preparation = Stopwatch.GetElapsedTime(start);
                    using var hub = new HubClient();
                    var index = await PinnedOnnxPackage.PrepareAsync(hub, package, bytes, cancellationToken).ConfigureAwait(false);
                    return await SubmitCompiledStagesAsync(subtask, leaseId, capacities, index.Graph, null,
                        digest, preparation, authToken, cancellationToken, index.Files).ConfigureAwait(false);
                }
                if (limits.MaxStageModelBytes > OnnxMemory.CompilerWireLimit(resources.RamBytes, 0))
                    throw new InvalidDataException("The stage exceeds the compiler's reservation.");
                var folder = Directory.CreateTempSubdirectory("InfiniteGPU-Compiler-");
                string path = Path.Combine(folder.FullName, "source.onnx");
                try
                {
                    string digest = await _artifacts.DownloadCompilationAsync(modelUrl, path, resources.DiskBytes,
                        authToken, cancellationToken).ConfigureAwait(false);
                    await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 65536,
                        FileOptions.Asynchronous | FileOptions.RandomAccess | FileOptions.DeleteOnClose);
                    long start = Stopwatch.GetTimestamp();
                    var source = await new OnnxSignatureReader(file, cancellationToken)
                        .IndexForCompilationAsync().ConfigureAwait(false);
                    return await SubmitCompiledStagesAsync(subtask, leaseId, capacities, source.Metadata,
                        source.Streams, digest, Stopwatch.GetElapsedTime(start), authToken, cancellationToken)
                        .ConfigureAwait(false);
                }
                finally
                {
                    File.Delete(path);
                    folder.Delete();
                }
            }
            var modelBytes = await DownloadModelAsync(modelUrl, cancellationToken).ConfigureAwait(false);
            return await SubmitCompiledStagesAsync(subtask, leaseId, capacities, modelBytes, null,
                Convert.ToHexStringLower(SHA256.HashData(modelBytes)), TimeSpan.Zero, authToken, cancellationToken)
                .ConfigureAwait(false);
        }

        private async Task<(double Seconds, long Bytes)> SubmitCompiledStagesAsync(SubtaskDto subtask, Guid leaseId,
            StageCapacityDto[]? capacities, byte[] modelBytes, IReadOnlyDictionary<string, Stream>? streams,
            string sourceDigest, TimeSpan preparation, string authToken, CancellationToken cancellationToken,
            IReadOnlyDictionary<string, long>? pinned = null)
        {
            var inputs = await _inputParsingService.BuildNamedInputsAsync(subtask.ParametersJson, cancellationToken, authToken, modelBytes)
                .ConfigureAwait(false);
            var target = subtask.ExecutionSpec?.Partitioning?.TargetStageMemoryBytes ?? 0;
            int requested = subtask.ExecutionSpec?.Partitioning?.RequestedStageCount ?? 0;
            int microBatches = subtask.ExecutionSpec?.Partitioning?.MicroBatchCount ?? 1;
            if (capacities is not { Length: > 0 })
            {
                var snapshot = await _hardwareMetricsService.CollectAsync(cancellationToken).ConfigureAwait(false);
                var safety = subtask.ResourceRequirements?.SafetyFactor ?? .8m;
                capacities = [new(OnnxMemory.GraphCapacity((long)(SharedMemory(snapshot.Memory.AvailableGb) * safety), false),
                    (long)(SharedDisk(snapshot.Storage.FreeGb) * safety))];
            }
            using var stages = _onnxModelCompilerService.CompileSource(modelBytes, inputs, target, streams, requested,
                cancellationToken, microBatches, capacities, subtask.ExecutionSpec?.Compilation, pinned).GetEnumerator();
            var uploaded = new List<ExecutionStageSubmissionDto>();
            var levelByIndex = new Dictionary<int, int>();
            long working = modelBytes.LongLength;
            while (true)
            {
                long start = Stopwatch.GetTimestamp();
                if (!stages.MoveNext()) break;
                var stage = stages.Current;
                var digest = Convert.ToHexStringLower(SHA256.HashData(stage.ModelBytes));
                preparation += Stopwatch.GetElapsedTime(start);
                if (streams != null) working = Math.Max(working, modelBytes.LongLength + 2 * stage.ModelBytes.LongLength);
                var upload = await RequestUploadUrlAsync(subtask.TaskId, subtask.Id, $"stage-{stage.Index}", "onnx",
                    TaskUploadFileType.PlanStage, authToken, cancellationToken).ConfigureAwait(false);
                using (var content = new ByteArrayContent(stage.ModelBytes))
                {
                    content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    content.Headers.Add("x-ms-blob-type", "BlockBlob");
                    var uploadStart = Stopwatch.GetTimestamp();
                    using var response = await _httpClient.PutAsync(upload.UploadUri, content, cancellationToken).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();
                    _transfers.Record(true, stage.ModelBytes.LongLength, Stopwatch.GetElapsedTime(uploadStart));
                }
                var level = stage.PredecessorIndices.Count == 0
                    ? 0
                    : stage.PredecessorIndices.Max(index => levelByIndex[index]) + 1;
                levelByIndex[stage.Index] = level;
                uploaded.Add(new ExecutionStageSubmissionDto
                {
                    Index = stage.Index,
                    TopologyLevel = level,
                    ModelBlobUri = upload.BlobUri,
                    ModelSha256 = digest,
                    ModelSizeBytes = stage.MaterializedBytes,
                    EstimatedPeakMemoryBytes = stage.EstimatedMemoryBytes,
                    InputNames = stage.InputNames,
                    OutputNames = stage.OutputNames,
                    PredecessorIndices = stage.PredecessorIndices,
                    IsTerminal = stage.IsTerminal
                });
            }

            var submission = new ExecutionPlanSubmissionDto
            {
                TaskId = subtask.TaskId,
                CompilerSubtaskId = subtask.Id,
                LeaseId = leaseId,
                SourceModelSha256 = sourceDigest,
                MicroBatchCount = subtask.ExecutionSpec?.Partitioning?.MicroBatchCount ?? 1,
                Stages = uploaded
            };
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(_httpClient.BaseAddress!, $"api/tasks/{subtask.TaskId:D}/execution-plan"));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            request.Content = JsonContent.Create(submission, options: SerializerOptions);
            using var planResponse = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            planResponse.EnsureSuccessStatusCode();
            return (preparation.TotalSeconds, working);
        }

        private Task<UploadUrlResponse> RequestUploadUrlAsync(Guid taskId, Guid subtaskId, string name,
            string extension, TaskUploadFileType fileType, string authToken, CancellationToken cancellationToken) =>
            RequestUploadUrlAsync(_httpClient, taskId, subtaskId, name, extension, fileType, authToken, cancellationToken, personal: false);

        private static async Task<UploadUrlResponse> RequestUploadUrlAsync(HttpClient client, Guid taskId, Guid subtaskId,
            string name, string extension, TaskUploadFileType fileType, string authToken, CancellationToken cancellationToken, bool personal)
        {
            var route = personal ? "api/personal/tasks/upload-url" : "api/tasks/upload-url";
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(client.BaseAddress!, route));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);
            request.Content = JsonContent.Create(new
            {
                taskId, subtaskId, inputName = name, fileExtension = extension, fileType
            }, options: SerializerOptions);
            using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<UploadUrlResponse>(SerializerOptions, cancellationToken)
                .ConfigureAwait(false) ?? throw new InvalidOperationException("Upload URL response was empty.");
        }

        private async Task<object> UploadCheckpointAsync(SubtaskDto subtask, byte[] checkpoint, TrainingCheckpointReportDto report, string authToken,
            string name, CancellationToken cancellationToken)
        {
            var upload = await RequestUploadUrlAsync(subtask.TaskId, subtask.Id, name, "ckpt",
                TaskUploadFileType.CheckpointShard, authToken, cancellationToken).ConfigureAwait(false);
            using var content = new ByteArrayContent(checkpoint);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.Add("x-ms-blob-type", "BlockBlob");
            var start = Stopwatch.GetTimestamp();
            using var response = await _httpClient.PutAsync(upload.UploadUri, content, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            _transfers.Record(true, checkpoint.LongLength, Stopwatch.GetElapsedTime(start));
            return new { tensorName = "updated_weights", fileUrl = upload.BlobUri, payloadType = "Binary", format = "ckpt", training = report };
        }

        private sealed record UploadUrlResponse(string BlobUri, string UploadUri, DateTimeOffset ExpiresAtUtc);

        private static long GigabytesToBytes(double? gigabytes)
        {
            if (gigabytes is null || gigabytes <= 0)
            {
                return 0;
            }

            return checked((long)(gigabytes.Value * 1024d * 1024d * 1024d));
        }

        private HubConnection BuildHubConnection(string token, string deviceIdentifier)
        {
            var hubUri = new Uri(Constants.Constants.BackendBaseUri,
                $"taskhub?deviceIdentifier={Uri.EscapeDataString(deviceIdentifier)}");

            return new HubConnectionBuilder()
                .WithUrl(hubUri, options => { options.AccessTokenProvider = () => Task.FromResult(token)!; })
                .AddJsonProtocol(options => options.PayloadSerializerOptions.PropertyNameCaseInsensitive = true)
                .Build();
        }

        private async Task DisposeHubConnectionAsync()
        {
            HubConnection? connection;

            lock (_syncRoot)
            {
                connection = _hubConnection;
                _hubConnection = null;
            }

            _hubConnectionDisposable?.Dispose();
            _hubConnectionDisposable = null;

            if (connection is null)
            {
                return;
            }

            try
            {
                if (connection.State != HubConnectionState.Disconnected)
                {
                    await connection.StopAsync().ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BackgroundWorkService] Error stopping hub connection during disposal: {ex}");
                _telemetryService.TrackException(ex, new Dictionary<string, string>
                {
                    ["context"] = "DisposeHubConnectionAsync",
                    ["detail"] = "Error stopping hub connection during disposal"
                });
            }

            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[BackgroundWorkService] Error disposing hub connection: {ex}");
                _telemetryService.TrackException(ex, new Dictionary<string, string>
                {
                    ["context"] = "DisposeHubConnectionAsync",
                    ["detail"] = "Error disposing hub connection"
                });
            }
        }

        private IReadOnlyList<string> CurrentModels(CancellationToken ct) =>
            _language.CachedModels(ct).Concat(_modelCacheService.GetCachedModelUrls()).Take(64).ToArray();

        private Task<byte[]> FetchModelAsync(string uriString, CancellationToken cancellationToken) =>
            _artifacts.DownloadModelAsync(uriString, Volatile.Read(ref _authToken), cancellationToken);

        private async Task<byte[]> DownloadModelAsync(string uriString, CancellationToken cancellationToken) =>
            ModelCacheService.Safe(uriString)
                ? (await _modelCacheService.GetOrFetchAsync(uriString, null, FetchModelAsync, cancellationToken)
                    .ConfigureAwait(false)).Bytes
                : await FetchModelAsync(uriString, cancellationToken).ConfigureAwait(false);

        private static Uri? ResolveModelUri(SubtaskDto subtask)
        {
            if (TryCreateUri(subtask.OnnxModel?.ReadUri, out var readUri))
            {
                return readUri;
            }

            return null;
        }

        private static bool TryCreateUri(string? value, out Uri? uri)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                uri = null;
                return false;
            }

            if (Uri.TryCreate(value, UriKind.Absolute, out var absolute))
            {
                uri = absolute;
                return true;
            }

            if (Uri.TryCreate(Constants.Constants.BackendBaseUri, value, out var relative))
            {
                uri = relative;
                return true;
            }

            uri = null;
            return false;
        }

        private sealed record ExecutionQueueItem(ExecutionRequestedDto Payload);

        // Implementing ITaskHubClient for Strong Typing
        private sealed class TaskHubClientSubscriber : ITaskHubClient
        {
            private readonly BackgroundWorkService _service;

            public TaskHubClientSubscriber(BackgroundWorkService service)
            {
                _service = service;
            }

            public Task OnExecutionRequested(ExecutionRequestedDto payload)
            {
                return _service.HandleExecutionRequestedAsync(payload);
            }

            public Task OnSubtaskAccepted(SubtaskDto subtask) => Task.CompletedTask;
            public Task OnProgressUpdate(SubtaskProgressUpdateDto payload) => Task.CompletedTask;
            public Task OnExecutionAcknowledged(ExecutionAcknowledgedDto payload) => Task.CompletedTask;
            public Task OnComplete(SubtaskCompletionDto payload) => Task.CompletedTask;
            public Task OnFailure(SubtaskFailureDto payload) => Task.CompletedTask;
            public Task OnAvailableSubtasksChanged(AvailableSubtasksChangedDto payload) => Task.CompletedTask;
            public Task TaskUpdated(TaskDto task) => Task.CompletedTask;
            public Task TaskCompleted(TaskDto task) => Task.CompletedTask;
            public Task TaskFailed(TaskDto task) => Task.CompletedTask;
        }
    }

    public enum ExecutionProviderDevice
    {
        Cpu,
        Gpu,
        Npu
    }
}
