using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Backend.Features.OpenAI.Application;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;
using Reservation = InfiniteGPU.Backend.Features.Language.Infrastructure.LanguageStore.Reservation;

namespace InfiniteGPU.Backend.Features.Language.Application;

public sealed class ExecutionBroker(
    IOptions<LanguageOptions> options, RelayQuota quota, IServiceScopeFactory services,
    TimeProvider clock, IHubContext<TaskHub, ITaskHubClient> hub, IHostApplicationLifetime app, ILogger<ExecutionBroker> log,
    CompletionFeed? completions = null)
    : IHostedService
{
    private sealed record Seat(ExecutionRoom Room, int Index, string Ticket);
    private sealed record Active(Seat[] Seats, Task Lifetime);
    private enum OpenResult { Ready, Invalid, Failed }

    private readonly Dictionary<Guid, Active> _rooms = [];
    private readonly Dictionary<Guid, Task<OpenResult>> _opening = [];
    private readonly Dictionary<string, Seat> _tickets = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly LanguageOptions _limits = options.Value;
    private readonly CancellationTokenSource _shutdown = CancellationTokenSource.CreateLinkedTokenSource(app.ApplicationStopping);
    // One instance serves a small database. Bound both queued joins and simultaneous admission reads.
    private readonly SemaphoreSlim _joins = new(Math.Clamp(options.Value.MaxSessions * options.Value.MaxWorkers * 2, 16, 512));
    private readonly SemaphoreSlim _reads = new(Math.Clamp(options.Value.MaxSessions, 2, 8));

    public async Task<LanguageTicketDto> JoinAsync(LanguageStore store, string user, LanguageTicketRequest request,
        CancellationToken ct)
    {
        if (request.LeaseId == Guid.Empty || request.SubtaskId == Guid.Empty || string.IsNullOrWhiteSpace(user))
            throw new UnauthorizedAccessException();
        if (!await _joins.WaitAsync(0, ct)) throw new InvalidOperationException("The cluster is busy.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(_limits.ConnectSeconds));
            var token = timeout.Token;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var access = await AuthorizeAsync(store, request, user, token);
                Task<OpenResult>? opening = null;
                Active? prior;
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (!_rooms.TryGetValue(access.Job, out prior))
                    {
                        if (!_opening.TryGetValue(access.Job, out opening))
                        {
                            if (_rooms.Count + _opening.Count >= _limits.MaxSessions)
                                throw new InvalidOperationException("The cluster is at its session limit.");
                            _opening.Add(access.Job, opening = OpenAsync(access));
                        }
                    }
                    else if (Matches(prior, access)) return Issue(prior, access);
                }

                if (prior != null)
                {
                    // A late HTTP request must never evict a newer cohort. Re-check the whole previous
                    // reservation in one narrow read before retiring a superseded room.
                    try
                    {
                        await CheckLeasesAsync(prior.Seats[0].Room.Members, token);
                    }
                    catch (UnauthorizedAccessException)
                    {
                        await prior.Seats[0].Room.AbortAsync();
                        await prior.Lifetime.WaitAsync(token);
                        continue;
                    }
                    throw new UnauthorizedAccessException();
                }
                var result = await opening!.WaitAsync(token);
                if (result == OpenResult.Failed) throw new InvalidOperationException("Failed to load the reservation.");
                lock (_gate)
                {
                    token.ThrowIfCancellationRequested();
                    if (result != OpenResult.Ready || !_rooms.TryGetValue(access.Job, out var current) ||
                        !Matches(current, access)) throw new UnauthorizedAccessException();
                    return Issue(current, access);
                }
            }
            throw new UnauthorizedAccessException();
        }
        finally { _joins.Release(); }
    }

    private static bool Matches(Active room, Reservation access) =>
        room.Seats.Length == access.Count && (uint)access.Index < room.Seats.Length &&
        room.Seats[access.Index].Room.Members[access.Index] is { } member &&
        member.Owner == access.Owner && member.Lease == access.Lease;

    private LanguageTicketDto Issue(Active active, Reservation access)
    {
        var seat = active.Seats[access.Index];
        if (!seat.Room.CanJoin(seat.Index) || access.Expires <= clock.GetUtcNow().UtcDateTime)
            throw new UnauthorizedAccessException();
        return new(seat.Ticket, seat.Room.ExpiresUtc) { AdditionalTransferSeconds = seat.Room.AdditionalTransferSeconds };
    }

    private async Task<Reservation> AuthorizeAsync(LanguageStore store, LanguageTicketRequest request,
        string user, CancellationToken ct)
    {
        await _reads.WaitAsync(ct);
        try { return await store.AuthorizeAsync(request, user, ct); }
        finally { _reads.Release(); }
    }

    private async Task<DateTime> CheckLeasesAsync(ReservedMember[] members, CancellationToken ct)
    {
        await _reads.WaitAsync(ct);
        try
        {
            await using var scope = services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<LanguageStore>().ExpiryAsync(members, ct);
        }
        finally { _reads.Release(); }
    }

    private async Task<(ReservedMember[] Members, DateTime Expires, AdapterRow[] Shards)> LoadAsync(
        Reservation access, CancellationToken ct)
    {
        await _reads.WaitAsync(ct);
        try
        {
            await using var scope = services.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<LanguageStore>();
            var (members, expires) = await store.ActiveAsync(access, _limits, ct);
            AdapterRow[] shards = members[0].ResumeFromTaskId is { } source
                ? await store.CheckpointsAsync(source, members[0].Owner, ct) : [];
            if (members[0].Assignment.Job.Resume && shards.Length is < 1 or > 256)
                throw new InvalidDataException("Invalid checkpoint set.");
            return (members, expires, shards);
        }
        finally { _reads.Release(); }
    }

    private async Task<OpenResult> OpenAsync(Reservation access)
    {
        // Load once per job in a separate scope. Cancelling one caller must not dispose a shared query.
        await Task.Yield();
        bool installed = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(_limits.ConnectSeconds));
            var token = timeout.Token;
            var (members, expires, shards) = await LoadAsync(access, token);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (expires <= clock.GetUtcNow().UtcDateTime) return OpenResult.Invalid;
                var room = new ExecutionRoom(members, shards, expires, _limits, quota, services,
                    CheckLeasesAsync, clock, hub, log, _shutdown.Token, completions);
                var seats = members.Select((_, i) => new Seat(room, i, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)))).ToArray();
                foreach (var seat in seats) _tickets.Add(seat.Ticket, seat);
                _rooms.Add(access.Job, new Active(seats, RunAsync(room, seats)));
                _opening.Remove(access.Job);
                installed = true;
            }
            return OpenResult.Ready;
        }
        catch (UnauthorizedAccessException) { return OpenResult.Invalid; }
        catch (Exception ex)
        {
            log.LogWarning("Model task {TaskId} reservation unavailable ({Reason})", access.Job, ex.GetType().Name);
            return OpenResult.Failed;
        }
        finally { if (!installed) lock (_gate) _opening.Remove(access.Job); }
    }

    private async Task RunAsync(ExecutionRoom room, Seat[] seats)
    {
        await Task.Yield();
        try { await room.RunAsync(); }
        finally
        {
            lock (_gate)
            {
                _rooms.Remove(room.JobId);
                foreach (var seat in seats) _tickets.Remove(seat.Ticket);
            }
        }
    }

    public async Task AcceptAsync(HttpContext context, int? target)
    {
        if (!context.WebSockets.IsWebSocketRequest || !context.Request.IsHttps &&
            (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address)))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var values = context.Request.Headers[ClusterProtocol.Header];
        Seat? seat;
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || values.Count != 1 || values[0] is not { Length: 64 } secret ||
                !_tickets.TryGetValue(secret, out seat) || !seat.Room.TryReserveSocket(seat.Index, target))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
        }

        try
        {
            // Redeem once, against current ownership, before disclosing the prompt or file grants.
            if (target == null)
            {
                var member = seat.Room.Members[seat.Index];
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, seat.Room.Lifetime);
                var current = await AuthorizeAsync(context.RequestServices.GetRequiredService<LanguageStore>(),
                    new LanguageTicketRequest(member.Lease.SubtaskId, member.Lease.LeaseId),
                    member.Lease.ProviderId, lifetime.Token);
                if (current.Job != seat.Room.JobId || current.Index != seat.Index || current.Count != seat.Room.Members.Length ||
                    current.Lease != member.Lease || current.Owner != member.Owner)
                    throw new UnauthorizedAccessException();
            }

            seat.Room.Lifetime.ThrowIfCancellationRequested();
            // Both the broker and an idle native worker may have no pending application read during
            // a long download or computation. Unsolicited PONGs keep the proxy path active in that case.
            using var socket = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = Timeout.InfiniteTimeSpan
            });
            var seconds = target != null ? seat.Room.LinkSeconds : seat.Room.ControlSeconds;
            var channel = new SocketChannel(socket, TimeSpan.FromSeconds(seconds),
                target != null ? _limits.FrameBytes : ClusterProtocol.ControlBytes);
            try { await seat.Room.AttachAsync(seat.Index, target, channel, context.RequestAborted); }
            finally
            {
                // A close handshake should not hold an HTTP request open for an entire training deadline.
                var closed = channel.DisposeAsync().AsTask();
                try { await closed.WaitAsync(TimeSpan.FromSeconds(2)); }
                catch (Exception ex) when (ex is TimeoutException or IOException or WebSocketException or InvalidOperationException)
                {
                    // This half may already have handed off to a private connection. A transport
                    // close failure after the handoff does not invalidate the private session.
                    socket.Abort();
                }
            }
        }
        catch (Exception ex)
        {
            await seat.Room.AbortAsync();
            if (!context.Response.HasStarted)
                context.Response.StatusCode = ex is UnauthorizedAccessException ? StatusCodes.Status403Forbidden :
                    StatusCodes.Status503ServiceUnavailable;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    // Explicit cancellation is already committed in SQL. Close the matching room promptly rather
    // than allowing another inference step while waiting for the periodic reservation check.
    internal Task AbortTaskAsync(Guid taskId, string owner)
    {
        ExecutionRoom room;
        lock (_gate)
        {
            if (!_rooms.TryGetValue(taskId, out var current)) return Task.CompletedTask;
            room = current.Seats[0].Room;
            if (room.Members[0].Owner != owner) return Task.CompletedTask;
        }
        return room.AbortAsync();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cancelled = _shutdown.CancelAsync();
        Task[] pending;
        lock (_gate) pending = [cancelled, .. _opening.Values, .. _rooms.Values.Select(a => a.Lifetime)];
        await Task.WhenAll(pending).WaitAsync(cancellationToken);
    }
}
