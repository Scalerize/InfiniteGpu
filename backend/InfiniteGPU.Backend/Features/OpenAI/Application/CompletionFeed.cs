using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Infrastructure;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.OpenAI.Application;

/// <summary>
/// One shared admission and final SQL read per live request ID on this single-instance host.
/// The latest complete prefix replaces the previous one, so a slow reader never queues tokens.
/// </summary>
public sealed partial class CompletionFeed(IServiceScopeFactory services, IHostApplicationLifetime app,
    IOptions<InferenceOptions> settings, ILogger<CompletionFeed> log)
{
    internal sealed record Snapshot(Guid Attempt, string Prefix, bool Terminal, bool Interrupted, Task Changed);

    internal sealed class Entry(CompletionInput input)
    {
        internal readonly Guid Job = input.Id;
        internal readonly CompletionAccess Access = input.Access;
        internal readonly string Digest = input.Digest;
        internal readonly bool Chat = input.Chat;
        internal Task<CompletionTicket> Admission = null!;
        internal Task<CompletionResult>? Result;
        internal int Readers;
        internal bool Closing;
        internal bool Retain;
        internal bool Terminal;
        internal bool Failing;
        internal bool Interrupted;
        internal int Writing;
        internal bool Published;
        internal Guid Attempt;
        internal string Prefix = "";
        internal TaskCompletionSource Signal = NewSignal();

        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void Notify()
        {
            var previous = Signal;
            Signal = NewSignal();
            previous.TrySetResult();
        }
    }

    private readonly Dictionary<Guid, Entry> _active = [];
    private readonly Lock _gate = new();
    // A detached request releases its HTTP slot immediately, so check the owner's outstanding
    // SQL jobs under a bounded admission gate. Hash collisions only serialize two admissions.
    private readonly SemaphoreSlim[] _detached = Enumerable.Range(0, settings.Value.MaxConcurrentRequests)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private int _readers;

    internal Subscription Listen(CompletionInput input)
    {
        lock (_gate)
        {
            if (_readers >= settings.Value.MaxWaiters) throw CompletionError.Busy();
            if (!_active.TryGetValue(input.Id, out var item))
            {
                if (_active.Count >= settings.Value.MaxWaiters) throw CompletionError.Busy();
                item = new Entry(input) { Admission = SubmitAsync(input) };
                _active.Add(input.Id, item);
            }
            else if (item.Access != input.Access || item.Digest != input.Digest || item.Closing)
                throw CompletionError.Conflict();
            _readers++;
            item.Readers++;
            return new Subscription(this, item);
        }
    }

    internal void Started(Guid job, string owner, Guid attempt)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(job, out var item) || item.Access.Owner != owner || item.Closing || item.Terminal ||
                item.Interrupted || item.Failing || item.Attempt != Guid.Empty || attempt == Guid.Empty) return;
            item.Attempt = attempt;
            item.Notify();
        }
    }

    internal void Report(Guid job, string owner, Guid attempt, string prefix)
    {
        lock (_gate)
        {
            // A revoked room can still have a buffered progress frame. Only Started may bind
            // a new attempt, and an old lease cannot publish into its replacement.
            if (!_active.TryGetValue(job, out var item) || item.Access.Owner != owner || item.Closing || item.Terminal ||
                item.Interrupted || item.Failing || item.Attempt != attempt || attempt == Guid.Empty || item.Prefix == prefix) return;
            item.Prefix = prefix;
            item.Notify();
        }
    }

    // Called with the SQL parent locked, before deciding whether a failed attempt is retryable.
    // This is an in-memory decision only. Once a reader may have received text, no other
    // reservation may produce a different answer for the same idempotency key.
    internal bool StopAfterOutput(Guid job)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(job, out var item)) return false;
            item.Failing = true;
            return item.Published || item.Writing != 0;
        }
    }

    internal void EndAttempt(Guid job, bool terminal, bool failed = false)
    {
        lock (_gate)
        {
            if (!_active.TryGetValue(job, out var item) || item.Terminal) return;
            item.Terminal = terminal;
            item.Failing = false;
            if (!terminal || failed)
            {
                item.Interrupted = item.Published || item.Writing != 0;
                item.Attempt = Guid.Empty;
                item.Prefix = "";
            }
            if (terminal && item.Readers == 0 && !item.Closing) _active.Remove(job);
            item.Notify();
        }
    }

    private async Task<CompletionTicket> SubmitAsync(CompletionInput input)
    {
        // The stream is installed before the first DB operation. An immediate worker completion
        // cannot be lost. One HTTP cancellation cannot dispose a scope another subscriber needs.
        await Task.Yield();
        await using var scope = services.CreateAsyncScope();
        var admissions = scope.ServiceProvider.GetRequiredService<CompletionAdmission>();
        if (!input.Detached) return await admissions.SubmitAsync(input, app.ApplicationStopping);
        var index = (int)((uint)StringComparer.Ordinal.GetHashCode(input.Access.Owner) % (uint)_detached.Length);
        var gate = _detached[index];
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(5), app.ApplicationStopping)) throw CompletionError.Busy();
        try { return await admissions.SubmitAsync(input, app.ApplicationStopping); }
        finally { gate.Release(); }
    }

    private async Task<CompletionResult> ReadAsync(Entry item)
    {
        await Task.Yield();
        await using var scope = services.CreateAsyncScope();
        var output = await scope.ServiceProvider.GetRequiredService<CompletionStore>()
            .ReadAsync(item.Job, item.Access, item.Chat, app.ApplicationStopping);
        return output.Result ?? throw CompletionError.Interrupted();
    }

    [LoggerMessage(4711, LogLevel.Warning, "Could not cancel abandoned completion {TaskId} ({Reason})")]
    private static partial void AbandonmentFailed(ILogger logger, Guid taskId, string reason);

    private async ValueTask LeaveAsync(Entry item, bool keep)
    {
        lock (_gate)
        {
            item.Retain |= keep;
            _readers--;
            if (--item.Readers != 0) return;
            // Losing the last HTTP connection after delivery must not void a valid settlement.
            // Keep the entry until a terminal notification so a racing replay joins the same run.
            if (item.Published && !item.Terminal && !item.Interrupted) return;
            if (item.Retain || item.Terminal || item.Admission.IsCanceled || item.Admission.IsFaulted)
            {
                _active.Remove(item.Job);
                return;
            }
            // Prevent a racing retry from subscribing between the last reader and SQL cancellation.
            item.Closing = true;
        }

        try
        {
            var ticket = await item.Admission;
            // A retry can disconnect before HTTP responds. It owns no cancellation right
            // over a detached task accepted earlier under this idempotency key.
            if (ticket.Terminal || ticket.PreviouslyDetached) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<TaskAssignmentService>()
                .AbandonCompletionAsync(item.Job, item.Access.Owner, item.Digest, timeout.Token);
        }
        catch (Exception ex)
        {
            if (item.Admission.IsCompletedSuccessfully)
                AbandonmentFailed(log, item.Job, ex.GetType().Name);
        }
        finally { lock (_gate) _active.Remove(item.Job); }
    }

    internal sealed class Subscription(CompletionFeed feed, Entry item) : IAsyncDisposable
    {
        private bool _retain;
        private int _disposed;
        internal Task<CompletionTicket> Admission => item.Admission;
        internal Snapshot Current()
        {
            lock (feed._gate) return new(item.Attempt, item.Prefix, item.Terminal, item.Interrupted, item.Signal.Task);
        }
        internal bool BeginWrite(Guid attempt)
        {
            lock (feed._gate)
            {
                if (item.Attempt != attempt || item.Failing || item.Terminal || item.Interrupted) return false;
                item.Writing++;
                return true;
            }
        }
        internal void EndWrite(bool written)
        {
            lock (feed._gate)
            {
                item.Writing--;
                item.Published |= written;
            }
        }
        internal Task<CompletionResult> ResultAsync()
        {
            lock (feed._gate) return item.Result ??= feed.ReadAsync(item);
        }
        internal void Retain() => _retain = true;
        public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0
            ? feed.LeaveAsync(item, _retain) : ValueTask.CompletedTask;
    }
}
