namespace InfiniteGPU.Runtime;

/// <summary>
/// Single-owner, in-memory publication of private weights and their validated checkpoint.
/// One instance per run. A failed stage terminates the run without publishing its candidate.
/// The immediately preceding successful commit can be read again after a lost acknowledgement.
/// </summary>
public sealed class TrainingStepTransaction<T> where T : class
{
    private sealed record Commit(int Step, string RequestSha256, T Result);

    private readonly object _gate = new();
    private readonly int _maximum;
    private Commit? _committed;
    private bool _executing;
    private bool _stopped;

    public TrainingStepTransaction(int maximum, Processor owner, TrainingCapabilities capabilities)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        if (!TrainingPhasePolicy.Allows(owner, capabilities, TrainingCapabilities.WeightUpdate) ||
            !TrainingPhasePolicy.Allows(owner, capabilities, TrainingCapabilities.Checkpoint))
            throw new NotSupportedException("The selected owner cannot commit a training checkpoint.");
        _maximum = maximum;
    }

    public int CommittedSteps { get { lock (_gate) return _committed?.Step ?? 0; } }

    /// <summary>
    /// Stage must work on a private copy and return only a complete, validated snapshot.
    /// It must not publish files or modify the original weights.
    /// </summary>
    public async Task<T> CommitAsync(int step, string requestSha256,
        Func<CancellationToken, Task<T>> stage, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stage);
        if (step < 1 || step > _maximum || requestSha256 is not { Length: 64 } ||
            !requestSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Invalid training step identity.");
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (_committed?.Step == step && _committed.RequestSha256 == requestSha256) return _committed.Result;
            if (_stopped || _executing || step - 1 != (_committed?.Step ?? 0))
                throw new InvalidOperationException("The training step is unavailable or conflicts with a prior step.");
            _executing = true;
        }

        try
        {
            var candidate = await stage(ct).ConfigureAwait(false)
                ?? throw new InvalidDataException("A training step requires a complete checkpoint.");
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                _committed = new Commit(step, requestSha256, candidate);
                _executing = false;
                return candidate;
            }
        }
        catch
        {
            lock (_gate)
            {
                _stopped = true;
                _executing = false;
            }
            throw;
        }
    }
}
