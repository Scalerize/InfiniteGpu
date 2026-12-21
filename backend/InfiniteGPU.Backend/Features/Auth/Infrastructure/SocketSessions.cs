using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

/// <summary>Passive browsers receive group pushes without invoking hub methods. Recheck their sessions in batches.</summary>
public sealed class SocketSessions(IServiceScopeFactory services, IOptions<JwtOptions> options, TimeProvider time,
    ILogger<SocketSessions> log) : BackgroundService
{
    private sealed record Registration(string Owner, string? Stamp, HubCallerContext Connection);
    private sealed record Version(string Id, string? SecurityStamp);
    private static readonly Func<AppDbContext, string[], IAsyncEnumerable<Version>> Active =
        EF.CompileAsyncQuery((AppDbContext db, string[] ids) =>
            db.Users.AsNoTracking().Where(u => ids.Contains(u.Id) && u.IsActive)
                .Select(u => new Version(u.Id, u.SecurityStamp)));

    private readonly Dictionary<string, Registration> _sockets = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    internal bool Attach(string owner, string? stamp, HubCallerContext connection)
    {
        lock (_gate)
            return _sockets.Count < options.Value.MaxCachedSessions &&
                _sockets.TryAdd(connection.ConnectionId, new(owner, stamp, connection));
    }

    internal void Detach(HubCallerContext connection)
    {
        lock (_gate) _sockets.Remove(connection.ConnectionId);
    }

    internal void Invalidate(string owner)
    {
        Registration[] closing;
        lock (_gate) closing = _sockets.Values.Where(s => s.Owner == owner).ToArray();
        foreach (var socket in closing) Abort(socket);
    }

    private static void Abort(Registration socket)
    {
        try { socket.Connection.Abort(); }
        catch (ObjectDisposedException) { } // A concurrent disconnect already closed the session.
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var period = TimeSpan.FromSeconds(options.Value.SessionCacheSeconds);
        using var timer = new PeriodicTimer(period, time);
        int failures = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await VerifyAsync(stoppingToken);
                failures = 0;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                log.LogWarning("SignalR session check failed ({Reason})", ex.GetType().Name);
                if (++failures < 2) continue;
                // Do not keep sending private events indefinitely while validation is unavailable.
                Registration[] remaining;
                lock (_gate) remaining = _sockets.Values.ToArray();
                foreach (var socket in remaining) Abort(socket);
            }
        }
    }

    internal async Task VerifyAsync(CancellationToken ct)
    {
        Registration[] sessions;
        lock (_gate) sessions = _sockets.Values.ToArray();
        if (sessions.Length == 0) return;
        var active = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var owners in sessions.Select(s => s.Owner).Distinct(StringComparer.Ordinal).Chunk(256))
        {
            await foreach (var row in Active(db, owners).WithCancellation(ct))
                active.Add(row.Id, JwtService.Fingerprint(row.SecurityStamp));
        }

        foreach (var socket in sessions)
            if (!active.TryGetValue(socket.Owner, out var stamp) ||
                !(socket.Stamp == null && options.Value.AcceptLegacySessions || socket.Stamp == stamp))
                Abort(socket);
    }
}
