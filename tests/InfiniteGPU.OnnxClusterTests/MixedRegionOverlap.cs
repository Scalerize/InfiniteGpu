using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Shared.Hubs;
using InfiniteGPU.Contracts.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Hold only the test workers' first progress acknowledgements. Dispatch,
/// offers, pricing, storage, execution and settlement all follow the production path.</summary>
internal sealed class MixedRegionOverlap(DbContextOptions<AppDbContext> options) : IHubFilter
{
    private sealed record Participant(Guid Task, Guid Device, bool Local);
    private readonly TaskCompletionSource<Guid> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static readonly Func<AppDbContext, Guid, Guid, DateTime, IAsyncEnumerable<Participant>> Active =
        EF.CompileAsyncQuery((AppDbContext db, Guid first, Guid second, DateTime now) =>
            db.ExecutionLeases.AsNoTracking().Where(l => (l.Id == first || l.Id == second) &&
                l.ReleasedAtUtc == null && l.ExpiresAtUtc > now && l.Device.IsConnected &&
                l.Subtask.Status == SubtaskStatus.Executing && l.Subtask.DeviceId == l.DeviceId &&
                l.Subtask.Task.Mixed && !l.Subtask.Task.Personal && l.Subtask.Task.RegionExpiresAtUtc > now)
            .Select(l => new Participant(l.Subtask.TaskId, l.DeviceId, l.ProviderUserId == l.Subtask.Task.UserId)));

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext call,
        Func<HubInvocationContext, ValueTask<object?>> next)
    {
        var answer = await next(call);
        if (_release.Task.IsCompleted || call.HubMethodName != nameof(TaskHub.ReportLeaseProgress) ||
            call.HubMethodArguments is not [Guid, Guid lease, 5]) return answer;
        try
        {
            if (!_first.TrySetResult(lease))
            {
                await using var db = new AppDbContext(options);
                var active = await Active(db, await _first.Task, lease, DateTime.UtcNow).ToArrayAsync(call.Context.ConnectionAborted);
                if (active.Length != 2 || active[0].Device == active[1].Device || active[0].Task == active[1].Task ||
                    active[0].Local == active[1].Local)
                    throw new InvalidOperationException("Two distinct active local and network leases were required.");
                _release.TrySetResult();
            }
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(20), call.Context.ConnectionAborted);
        }
        catch (Exception error)
        {
            _release.TrySetException(error);
            throw;
        }
        return answer;
    }

    internal async Task RunAsync(Func<CancellationToken, Task> program, Func<CancellationToken, Task> independent,
        CancellationToken ct)
    {
        using var shared = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var primary = program(shared.Token);
        try
        {
            if (await Task.WhenAny(_first.Task, primary) == primary)
            {
                await primary;
                throw new InvalidOperationException("No delegated lease was observed.");
            }
            await independent(shared.Token);
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            await primary;
            Console.WriteLine("PASS Mixed overlapping delegated leases, owner and network, independent results.");
        }
        catch
        {
            _release.TrySetCanceled();
            await shared.CancelAsync();
            try { await primary; } catch (Exception) when (shared.IsCancellationRequested) { }
            throw;
        }
    }
}
