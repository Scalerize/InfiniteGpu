using System.Diagnostics;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;
using JobStatus = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Runtime.Delegation;

/// <summary>Serialize calls from the isolated program. Recover a lost response only with the original idempotency key.</summary>
public sealed class RemoteRegionSession : IRegionExecutor, IAsyncDisposable
{
    // Only the local diagnostic stream uses this counter. It is unrelated to account or job identifiers.
    private static int _nextTrace;
    private readonly int _trace = Interlocked.Increment(ref _nextTrace);
    private readonly RegionApi _api;
    private readonly RegionQuoteRequest _limits;
    private readonly RegionQuoteDto _quote;
    private readonly RegionBudget _budget;
    private readonly int _maxOperations;
    private readonly Action<RegionProgress> _progress;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _lifetime;
    private readonly Lazy<Task> _shutdown;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _path;
    private readonly RegionGraphCache _graphs = new();
    private int _closed;
    private int _calls;
    private int _operations;
    private long _reserved;
    private decimal _settled;
    private sealed record PreviousCall(Guid Task, RegionSourceDigests Sources, RegionSourceReuse? Reuse,
        Dictionary<string, string> Outputs);
    private PreviousCall? _previous;

    internal RemoteRegionSession(RegionApi api, RegionQuoteRequest limits, RegionQuoteDto quote, RegionBudget budget,
        int maxOperations, Action<RegionProgress> progress, CancellationToken ct)
    {
        _api = api;
        _limits = limits;
        _quote = quote;
        _budget = budget;
        _maxOperations = maxOperations;
        _progress = progress;
        _path = RegionApi.Path(quote.Target);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var remaining = quote.ExpiresAtUtc - DateTimeOffset.UtcNow;
        var duration = TimeSpan.FromSeconds(limits.DurationSeconds);
        _stop.CancelAfter(remaining <= TimeSpan.Zero ? TimeSpan.Zero : remaining < duration ? remaining : duration);
        _lifetime = _stop.Token;
        _shutdown = new(ShutdownAsync);
        _lifetime.UnsafeRegister(static state => _ = ((Lazy<Task>)state!).Value, _shutdown);
    }

    /// <summary>Only the scheduler may choose hardware inside the approved destination.</summary>
    public ExecutionPolicy Policy => new(null, true);
    public int MaxCalls => _quote.MaxCalls;

    public RegionResult Execute(TensorRegion region, IReadOnlyList<byte[]> inputs, ExecutionPolicy policy,
        CancellationToken cancellation)
    {
        bool entered = _gate.Wait(0, cancellation);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed) != 0, this);
            _lifetime.ThrowIfCancellationRequested();
            // Shutdown briefly takes the same gate to clear cached graphs. Only a live session can be busy.
            if (!entered) throw new InvalidOperationException("Concurrent delegation.");
            // Stopping any call terminates this sequential program, even if a transport is still waiting for data.
            using var registration = cancellation.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _stop);
            try
            {
                var result = SubmitAsync(region, inputs, policy, _lifetime).GetAwaiter().GetResult();
                _lifetime.ThrowIfCancellationRequested();
                return result;
            }
            catch
            {
                _stop.Cancel();
                throw;
            }
        }
        finally { if (entered) _gate.Release(); }
    }

    private sealed record Binding(string TensorName, string FileUrl, string PayloadType = "Binary");
    private sealed record Output(string TensorName, string PayloadType = "Binary", string FileFormat = "npy");
    private sealed record Inference(Binding[] Bindings, Output[] Outputs);
    private sealed record Submission(Guid TaskId, Guid InitialSubtaskId, string Name, string ModelUrl,
        Inference Inference, string Type = "Inference", bool FillBindingsViaApi = false)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public TaskResourceRequirementsDto? Resources { get; init; }
    }
    private sealed record Receipt(Guid Id, JobStatus? Status, bool? Personal, bool? Mixed, decimal? EstimatedCost);
    private readonly record struct Admission(decimal Ceiling, decimal? FinalCharge);
    private sealed record ExecutionReceipt(Guid TaskId, JobStatus Status, bool? Synthetic, string? Profile, Usage[]? Lines,
        string? Unit, int? ItemCount, string? MaximumUsd, string? ReservedUsd, string? ChargedUsd, bool? TransfersBilled);
    private sealed record Usage(Guid SubtaskId, string? Engine, string? Phase, bool? OwnDevice, string? ChargedUsd,
        string? PortableProfile, string? RegionPhase);

    private Task<RegionResult> SubmitAsync(TensorRegion region, IReadOnlyList<byte[]> inputs, ExecutionPolicy policy,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (policy != Policy)
            throw new NotSupportedException("Region policy does not match the authorized destination.");
        string phase = PortableRegionGraph.Phase(region);
        if (!RegionWorkload.AllowsPhase(_limits.TrainingPhases, phase, _calls + 1))
            throw new NotSupportedException("The approved session does not allow this logical phase.");
        if (_calls >= MaxCalls || region.Steps.Length > _maxOperations - _operations ||
            _budget.Unit > _budget.Maximum - _settled)
            throw new RegionLimitException();
        if (RegionBatch.RequiresSplit(region, ct))
            return RegionBatch.ExecuteAsync(region, inputs, _graphs, MaxCalls - _calls,
                _limits.MaxTransferBytes - _reserved, _budget.Unit, _budget.Maximum - _settled, SubmitPartAsync, ct);
        RegionPackage.Validate(region, inputs, ct);
        return SubmitPartAsync(region, inputs, RegionPackage.Describe(region, _graphs, ct), ct);
    }

    private async Task<RegionResult> SubmitPartAsync(TensorRegion region, IReadOnlyList<byte[]> inputs,
        RegionPackage package, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        long started = Stopwatch.GetTimestamp();
        string phase = PortableRegionGraph.Phase(region);
        if (!RegionWorkload.AllowsPhase(_limits.TrainingPhases, phase, _calls + 1))
            throw new NotSupportedException("The approved session does not allow this logical phase.");
        if (package.UploadBytes + package.DownloadBytes > _limits.MaxTransferBytes - _reserved)
            throw new RegionLimitException();
        if (_quote.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            throw new TimeoutException("Region quote expired.");
        _reserved += package.UploadBytes + package.DownloadBytes;
        int sequence = ++_calls;
        Guid id = Guid.NewGuid(), initial = Guid.NewGuid();
        var sessionId = Guid.ParseExact(_quote.QuoteId, "N");
        var scope = RegionSourceDigests.ScopeFor(sessionId, phase);
        var sources = new RegionSourceDigests(RegionSourceDigests.Compute(scope, package.Graph), new string[inputs.Count]);
        var previous = _previous;
        var sameGraph = previous != null && previous.Reuse?.Graph != true && previous.Sources.Graph == sources.Graph;
        var sameInputs = new List<int>();
        var fromOutputs = new List<RegionOutputReference>();
        var model = sameGraph ? ArtifactReference.Create(id, initial, TaskUploadFileType.Model, "model", "onnx") :
            await _api.UploadAsync(_path, id, initial, TaskUploadFileType.Model, "model", "onnx", package.Graph, ct)
                .ConfigureAwait(false);
        var bindings = new Binding[inputs.Count];
        for (int i = 0; i < inputs.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            string name = RegionModel.Name(i);
            byte[] npy = [.. package.Headers[i], .. inputs[i]];
            sources.Inputs[i] = RegionSourceDigests.Compute(scope, npy);
            var same = previous != null && i < previous.Sources.Inputs.Length &&
                previous.Reuse?.Includes(i + 1) != true && previous.Sources.Inputs[i] == sources.Inputs[i];
            if (same) sameInputs.Add(i);
            else if (previous != null && previous.Reuse?.Outputs == null &&
                previous.Outputs.TryGetValue(sources.Inputs[i], out var output))
            {
                fromOutputs.Add(new(i, output));
                same = true;
            }
            string uri = same ? ArtifactReference.Create(id, initial, TaskUploadFileType.Input, name, "npy") :
                await _api.UploadAsync(_path, id, initial, TaskUploadFileType.Input, name, "npy", npy, ct)
                    .ConfigureAwait(false);
            bindings[i] = new(name, uri);
        }
        Output[] outputs = region.Outputs.Select(i => new Output(RegionModel.Name(i))).ToArray();
        var submission = new Submission(id, initial, $"PyTorch region {sequence}", model, new(bindings, outputs))
        {
            Resources = region.RequiresManaged ? new TaskResourceRequirementsDto
            {
                KernelProfile = KernelProfileDto.ManagedRegion
            } : null
        };
        var workload = package.Workload with
        {
            InputSha256 = package.Fingerprint(id, inputs, ct),
            Sources = sources,
            Reuse = sameGraph || sameInputs.Count > 0 || fromOutputs.Count > 0
                ? new(previous!.Task, sameGraph, [.. sameInputs])
                    { Outputs = fromOutputs.Count == 0 ? null : [.. fromOutputs] } : null
        };
        var request = new RegionSubmission<Submission>(_quote.QuoteId, sequence, package.DownloadBytes, submission, workload);
        await using var delivery = workload.PortableProfile != null
            ? await _api.Artifacts.BeginDeliveryAsync(sessionId, id, region.Outputs.Select(i =>
                checked(region.Values[i].Bytes + RegionPackage.Header(region.Values[i]).Length)).ToArray(),
                region.HasVariableOutputs
                    ? (slot, prefix) => RegionPackage.OutputLength(region.Values[region.Outputs[slot]], prefix.Span)
                    : null, ct)
                .ConfigureAwait(false)
            : null;
        Admission job;
        try { job = await DispatchAsync(id, request, ct).ConfigureAwait(false); }
        catch (RegionSourceUnavailableException) when (workload.Reuse != null)
        {
            // Only a definitive refusal before reservation permits this one fallback.
            // Preserve the same task, sequence, grant, transfer ceiling and already uploaded files.
            ct.ThrowIfCancellationRequested();
            if (sameGraph)
                await _api.UploadAsync(_path, id, initial, TaskUploadFileType.Model, "model", "onnx", package.Graph, ct)
                    .ConfigureAwait(false);
            for (int index = 0; index < inputs.Count; index++)
            {
                if (!workload.Reuse.Includes(index + 1)) continue;
                ct.ThrowIfCancellationRequested();
                await _api.UploadAsync(_path, id, initial, TaskUploadFileType.Input, bindings[index].TensorName, "npy",
                    [.. package.Headers[index], .. inputs[index]], ct).ConfigureAwait(false);
            }
            workload = workload with { Reuse = null };
            job = await DispatchAsync(id, request with { Workload = workload }, ct).ConfigureAwait(false);
        }
        var (charge, completed, metered, own) = await VerifyReceiptAsync(id, initial, workload.PortableProfile,
            _limits.TrainingPhases ? phase : null, job, ct)
            .ConfigureAwait(false);
        // A direct channel opened for the first attempt cannot deliver a later attempt's output.
        var result = await RegionPackage.ReadAsync(_api, id, completed, scope, region, inputs, ct,
            completed == initial ? delivery : null).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        _operations += region.Steps.Length;
        _settled += charge;
        _previous = new(id, sources, workload.Reuse, result.Outputs);
        var elapsed = Stopwatch.GetElapsedTime(started);
        var uploaded = package.UploadBytes;
        if (workload.Reuse != null)
        {
            if (sameGraph) uploaded -= package.Graph.Length;
            for (int index = 0; index < inputs.Count; index++)
                if (workload.Reuse.Includes(index + 1))
                    uploaded -= package.Headers[index].Length + inputs[index].Length;
        }
        var execution = new DelegatedExecution(sequence, region.Steps.Length, region.Phase, metered, own,
            completed != initial, uploaded, result.Downloaded, result.DirectBytes, elapsed);
        RegionDiagnostics.RecordDelegation(_trace, execution, region);
        _progress(new(sequence, _operations, _reserved, _settled));
        return new(result.Tensors, new(Processor.Unverified, "Remote"), elapsed, [])
            { Delegation = execution, OutputDimensions = result.Dimensions };
    }

    private async Task<(decimal Charge, Guid Completed, Processor Metered, bool Own)> VerifyReceiptAsync(
        Guid id, Guid subtask, string? portable,
        string? logicalPhase, Admission admission, CancellationToken ct)
    {
        var receipt = await _api.RecoverAsync<ExecutionReceipt>($"/api/tasks/{id:D}/receipt", null, ct).ConfigureAwait(false);
        var processor = receipt.Profile switch
        {
            "gpu" => Processor.Gpu,
            "unified" => Processor.Npu,
            "cpu" or "memory" => Processor.Cpu,
            _ => throw new InvalidDataException("Unknown execution profile.")
        };
        if (receipt.TaskId != id || receipt.Status != JobStatus.Completed || receipt.Synthetic != false ||
            receipt.Lines is not [{ Phase: "inference", OwnDevice: bool own } line] ||
            line.SubtaskId == Guid.Empty || line.RegionPhase != logicalPhase ||
            (_quote.Target != RunTarget.Mixed && own != (_quote.Target == RunTarget.Personal)))
            throw new InvalidDataException("The execution receipt does not match the authorized accelerator.");

        // A portable lease can run an authorized accelerator within the CPU price.
        // A placement hint alone is not evidence that the lease allowed it.
        if (line.PortableProfile != null
            ? portable != WorkerEngineProfileDto.PortableRegionProfile ||
              line.PortableProfile != portable || processor != Processor.Cpu || line.Engine is not ("cpu" or "gpu" or "npu")
            : line.Engine != processor.ToString().ToLowerInvariant())
            throw new InvalidDataException("The metered engine does not match the execution profile.");

        var charged = RegionBudget.Usd(receipt.ChargedUsd);
        if (receipt.Unit != "item" || receipt.ItemCount != 1 || receipt.TransfersBilled != false ||
            RegionBudget.Usd(receipt.ReservedUsd) != 0 || RegionBudget.Usd(receipt.MaximumUsd) != admission.Ceiling ||
            charged > admission.Ceiling || RegionBudget.Usd(line.ChargedUsd) != charged || own && charged != 0 ||
            admission.FinalCharge is decimal final && final != charged)
            throw new InvalidDataException("The region receipt does not match the accepted reservation.");
        if (line.SubtaskId != subtask)
            await RegionAttemptProof.VerifyAsync(_api, id, subtask, line.SubtaskId, charged, logicalPhase, ct)
                .ConfigureAwait(false);
        var metered = line.Engine switch
        {
            "cpu" => Processor.Cpu,
            "gpu" => Processor.Gpu,
            "npu" => Processor.Npu,
            _ => throw new InvalidDataException("Unknown metered engine.")
        };
        return (charged, line.SubtaskId, metered, own);
    }

    private async Task<Admission> DispatchAsync(Guid id, RegionSubmission<Submission> request, CancellationToken ct)
    {
        try
        {
            var job = await _api.RecoverAsync<Receipt>(_path + "/region", request, ct).ConfigureAwait(false);
            // A replay of the create command reports the original reservation even when the
            // task already completed. Only a terminal GET reports the actual debit here.
            if (job.EstimatedCost is not decimal ceiling || ceiling < 0 || ceiling > _budget.Unit)
                throw new InvalidDataException("The scheduler exceeded the quoted unit price.");
            bool running = false;
            bool polled = false;
            while (true)
            {
                if (job.Id != id || job.Personal != (_quote.Target == RunTarget.Personal) ||
                    job.Mixed != (_quote.Target == RunTarget.Mixed))
                    throw new InvalidDataException("The scheduler returned a different job.");
                // A failed job can report a fully released hold. It is still terminal and must
                // never authorize a receipt, a download or a second call on this session.
                bool released = job.Status == JobStatus.Failed && job.EstimatedCost == 0;
                if (job.EstimatedCost is not decimal estimate || estimate < 0 || estimate > ceiling ||
                    job.Status != JobStatus.Completed && !released && estimate != ceiling)
                    throw new InvalidDataException("The scheduler changed the reserved amount.");
                if (job.Status == JobStatus.Completed) return new(ceiling, polled ? estimate : null);
                if (job.Status is not (JobStatus.Pending or JobStatus.Assigned or JobStatus.InProgress))
                    throw new InvalidOperationException("The delegated region failed.");
                if (!running && job.Status == JobStatus.InProgress)
                {
                    running = true;
                    _progress(new(request.Sequence - 1, _operations, _reserved, _settled + ceiling));
                }
                await Task.Delay(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                job = await _api.RecoverAsync<Receipt>($"/api/tasks/{id:D}", null, ct).ConfigureAwait(false);
                polled = true;
            }
        }
        catch (RegionSourceUnavailableException) when (request.Workload?.Reuse != null) { throw; }
        catch
        {
            try { await _api.CancelAsync(id).ConfigureAwait(false); }
            catch (Exception e) when (e is HttpRequestException or UnauthorizedAccessException or OperationCanceledException) { }
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _closed, 1);
        return new(_shutdown.Value);
    }

    private async Task ShutdownAsync()
    {
        bool interrupted = _lifetime.IsCancellationRequested || _gate.CurrentCount == 0;
        // Cancel synchronously on disposal. Keep I/O out of the token callback and
        // publish one cleanup task before any caller can wait on it.
        var canceled = _stop.CancelAsync();
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        // Close before waiting on a potentially blocked transport. The server serializes
        // closure with submission, so a racing submit cannot keep a reservation open.
        try
        {
            await _api.CloseAsync(_quote.Target, _quote.QuoteId).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound &&
            DateTimeOffset.UtcNow >= _quote.ExpiresAtUtc)
        {
            // The expiry job has already removed this session.
        }
        catch (Exception ex) when (interrupted && ex is HttpRequestException or UnauthorizedAccessException or OperationCanceledException)
        {
            // Keep the initiating failure. The server independently reclaims the hold on expiry.
        }
        finally
        {
            try { await canceled.ConfigureAwait(false); }
            finally
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                _graphs.Clear();
                _previous = null;
                _stop.Dispose();
                _gate.Release();
            }
        }
    }
}

public sealed class RegionLimitException() : InvalidOperationException("The approved region budget is exhausted.");
