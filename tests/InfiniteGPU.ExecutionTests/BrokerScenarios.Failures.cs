using System.Diagnostics;
using System.Net.WebSockets;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.DispatchTests;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private async Task RequeuedAsync(Group group)
    {
        var watch = Stopwatch.StartNew();
        int pause = 25;
        while (true)
        {
            var state = await StateAsync(group);
            Require(state is { Completed: 0, Earnings: 0, Charges: 0 });
            if (state.Open == 0 && state.Pending == group.Leases.Length) return;
            if (watch.Elapsed > TimeSpan.FromSeconds(8))
                throw new TimeoutException($"Group was not fully requeued. {state}");
            await Task.Delay(pause, _ct);
            pause = Math.Min(250, 2 * pause);
        }
    }

    private async Task FailuresAsync()
    {
        await FollowerDisconnectAsync();
        await RelayDisconnectAsync();
        await ColdStartAsync();
        await CapacityAsync();
        await RevocationAsync();
        await ProtocolAsync();
        await RelayPreflightAsync();
    }

    private async Task RelayDisconnectAsync()
    {
        await using var app = await HostAsync(Limits());
        var group = await SeedAsync(2);
        await using var session = await TicketsAsync(app, group);
        await StartAsync(session, group);
        await using var leader = Present(await session.TryConnectAsync(0, 1, _ct));
        await using var peer = Present(await session.TryConnectAsync(1, 1, _ct));
        await HelloAsync(leader, peer, group.Job.TaskId, 1, false);
        var request = new DecoderRequest(DecoderOp.Decode, group.Job.TaskId,
            Activations: new float[group.Job.Model.Config.HiddenSize]);
        await leader.SendAsync(MessageKind.Execute, DecoderCodec.Encode(request), _ct);
        (await peer.ReceiveAsync(4096, _ct)).Ensure(MessageKind.Execute);
        await peer.DisposeAsync();
        await RequeuedAsync(group);
        await using var db = database.Open();
        var failed = await db.Subtasks.IgnoreQueryFilters().Where(s => s.TaskId == group.Job.TaskId &&
            s.Status == SubtaskStatus.Failed).Select(s => s.Id).SingleAsync(_ct);
        Require(failed == group.Leases[1].SubtaskId);
        await app.StopAsync(_ct);
        Console.WriteLine("PASS lost relay response attributed to the follower even in the leader's pump.");
    }

    private async Task FollowerDisconnectAsync()
    {
        await using var app = await HostAsync(Limits());
        var group = await SeedAsync(3);
        await using var session = await TicketsAsync(app, group);
        await ConnectAsync(session, group);
        await using var db = database.Open();
        var lost = group.Leases[2];
        Require(await db.Devices.Where(d => d.Id == lost.DeviceId)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.IsConnected, false), _ct) == 1);
        await session.Controls[2].DisposeAsync();
        await RequeuedAsync(group);
        var rows = await db.Subtasks.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TaskId == group.Job.TaskId)
            .Select(s => new { s.Id, s.Status, s.ReplacedById, s.PriorAttempts, s.PreferredDeviceId }).ToArrayAsync(_ct);
        Require(rows.Length == 4 && rows.Single(s => s.Status == SubtaskStatus.Failed).Id == lost.SubtaskId);
        Require(rows.Single(s => s.PriorAttempts == 1).Id == rows.Single(s => s.Id == lost.SubtaskId).ReplacedById);
        foreach (var peer in group.Leases.Take(2))
            Require(rows.Any(s => s.Id == peer.SubtaskId && s.Status == SubtaskStatus.Pending &&
                s.PriorAttempts == 0 && s.PreferredDeviceId == peer.DeviceId));
        await app.StopAsync(_ct);
        Console.WriteLine("PASS offline follower alone replaced, leader and other peer retain their identities.");
    }

    private async Task RelayPreflightAsync()
    {
        // The prefill alone occupies 1 MiB, before any message headers or generation.
        // Never send an Execute body. A relay that waits for the payload will time out.
        await using var app = await HostAsync(Limits(relay: 1));
        var group = await SeedAsync(2, context: 4096);
        await using var session = await TicketsAsync(app, group);
        await ConnectAsync(session, group);
        await BeginAsync(session, group, positions: 4096);
        await using var a = Present(await session.TryConnectAsync(0, 1, _ct));
        await using var b = Present(await session.TryConnectAsync(1, 1, _ct));
        await HelloAsync(a, b, group.Job.TaskId, 1, false);
        await RequeuedAsync(group);
        await app.StopAsync(_ct);
        Console.WriteLine("PASS impossible relay detected after handshake, before first prefill frame, without partial credit.");
    }

    private async Task ReplacementAsync()
    {
        var old = await SeedAsync(2);
        await using var app = await HostAsync(Limits(maxSessions: 1));
        await using var stale = await TicketsAsync(app, old);
        await ConnectAsync(stale, old);
        await using var db = database.Open();
        var scheduler = database.Service(db);
        // SQL recovery can run before the in-memory room sees its next liveness check.
        database.Clock.Advance(121);
        var restored = await scheduler.RecoverExpiredAsync(_ct);
        Require(restored.Count == 2 && restored.All(r => r.WasReassigned));
        // During the cooldown each rank must move to the other PC. Preserve the old assignments
        // and leases for the final SQL audit, including rows hidden by the active plan filter.
        _previousAttempts.Add(old.Job.TaskId, old.Leases);
        var grants = await scheduler.ReserveBatchAsync(old.Leases.Select(l => l.DeviceId).ToArray(), _ct);
        Require(grants.Count == 2 && grants.All(g => g.Subtask.TaskId == old.Job.TaskId));
        var leases = grants.OrderBy(g => g.Subtask.ShardIndex).Select(g => new WorkerLease(g.Subtask.Id,
            g.LeaseId, g.Subtask.DeviceId!.Value, g.Subtask.AssignedProviderId!, g.ConnectionId)).ToArray();
        var next = old with { Leases = leases };
        Require(leases.Zip(old.Leases).All(pair => pair.First.DeviceId != pair.Second.DeviceId &&
            pair.First.SubtaskId != pair.Second.SubtaskId && pair.First.LeaseId != pair.Second.LeaseId));
        await using var session = await TicketsAsync(app, next);
        await StartAsync(session, next);
        var broker = app.Services.GetRequiredService<ExecutionBroker>();
        await ThrowsAsync<UnauthorizedAccessException>(() => JoinAsync(broker, old.Leases[0]));
        Require(await stale.TryConnectAsync(0, 1, _ct) == null);
        database.Clock.Advance(1);
        var elapsed = Task.Delay(250, _ct);
        var link = await ExchangeAsync(session, 1, Route.Relay, race: false);
        await CompleteAsync(session, next, Results(next, [link]), elapsed);
        await app.StopAsync(_ct);
        Console.WriteLine("PASS SQL recovery and simultaneous re-admission, stale controls and links cannot retire a new group.");
    }

    private async Task ColdStartAsync()
    {
        // A provider can legitimately spend a long time acquiring its pinned tensors. Advance the
        // SQL clock past the initial reservation and socket deadlines after renewing both leases.
        var limits = Limits(connect: 5);
        limits.StartupSeconds = 14400;
        var group = await SeedAsync(2, tied: true, expiry: 1);
        await using var app = await HostAsync(limits);
        await using var session = await TicketsAsync(app, group);
        await ConnectAsync(session, group);
        Require(session.Assignments[0].StartupSeconds == limits.StartupSeconds + limits.ConnectSeconds);
        Require(session.Assignments[1].StartupSeconds == limits.StartupSeconds);

        await using var db = database.Open();
        var next = database.Clock.GetUtcNow().UtcDateTime.AddSeconds(300);
        var ids = group.Leases.Select(l => l.LeaseId).ToArray();
        Require(await db.ExecutionLeases.Where(l => ids.Contains(l.Id))
            .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ExpiresAtUtc, next), _ct) == 2);
        database.Clock.Advance(180);
        await Task.Delay(1200, _ct);
        Require(await StateAsync(group) is { Open: 2, Earnings: 0, Charges: 0 });
        Require(await session.TryConnectAsync(0, null, _ct) == null);
        await BeginAsync(session, group);
        var elapsed = Task.Delay(250, _ct);
        var path = await ExchangeAsync(session, 1, Route.Relay, race: false);
        await CompleteAsync(session, group, Results(group, [path]), elapsed);
        await app.StopAsync(_ct);
        ReceiptChecks(group);
        Console.WriteLine("PASS slow startup with renewed leases, expired admission and later links, barrier and settlement.");
    }

    private async Task CapacityAsync()
    {
        var first = await SeedAsync(2);
        var second = await SeedAsync(1);
        await using var app = await HostAsync(Limits(connect: 1, maxSessions: 1));
        var broker = app.Services.GetRequiredService<ExecutionBroker>();
        await using var session = await TicketsAsync(app, first);
        await ThrowsAsync<InvalidOperationException>(() => JoinAsync(broker, second.Leases[0]));
        session.Controls.Add(Present(await session.TryConnectAsync(0, null, _ct)));
        await RequeuedAsync(first);
        Require(await session.TryConnectAsync(1, null, _ct) == null);
        await using var admitted = await TicketsAsync(app, second);
        await broker.StopAsync(_ct).WaitAsync(TimeSpan.FromSeconds(5), _ct);
        await RequeuedAsync(second);
        await app.StopAsync(_ct);
        Console.WriteLine("PASS bounded capacity, missing member, expired ticket, slot reused and shutdown.");
    }

    private async Task RevocationAsync()
    {
        var limits = Limits();
        limits.IdleSeconds = 1;
        await using var app = await HostAsync(limits);
        await using var db = database.Open();
        var moved = await SeedAsync(2);
        await using var stale = await TicketsAsync(app, moved);
        Guid device = moved.Leases[1].DeviceId;
        Require(await db.Devices.Where(d => d.Id == device)
            .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.LastConnectionId, "reconnected"), _ct) == 1);
        Require(await stale.TryConnectAsync(1, null, _ct) == null);
        await RequeuedAsync(moved);

        foreach (int missing in new[] { 0, 1 })
        {
            var expired = await SeedAsync(2);
            await using var loading = await TicketsAsync(app, expired);
            await ConnectAsync(loading, expired);
            Guid revoked = expired.Leases[missing].LeaseId;
            var previous = database.Clock.GetUtcNow().UtcDateTime.AddSeconds(-1);
            Require(await db.ExecutionLeases.Where(l => l.Id == revoked)
                .ExecuteUpdateAsync(setters => setters.SetProperty(l => l.ExpiresAtUtc, previous), _ct) == 1);
            await RequeuedAsync(expired);
        }

        var neverLinked = await SeedAsync(2);
        await using var late = await TicketsAsync(app, neverLinked);
        await StartAsync(late, neverLinked);
        await RequeuedAsync(neverLinked);
        Require(await late.TryConnectAsync(0, 1, _ct) == null);
        await app.StopAsync(_ct);
        Console.WriteLine("PASS connection changes, leader or peer lease expiration while loading, missing link after Begin.");
    }

    private async Task ProtocolAsync()
    {
        var limits = Limits();
        limits.MaxNewTokens = 64;
        await using var app = await HostAsync(limits);

        var replay = await SeedAsync(2);
        await using var control = await TicketsAsync(app, replay);
        await StartAsync(control, replay);
        await using var a = Present(await control.TryConnectAsync(0, 1, _ct));
        await using var b = Present(await control.TryConnectAsync(1, 1, _ct));
        await HelloAsync(a, b, replay.Job.TaskId, 1, false);
        // A second offer, disguised as free negotiation after a relay was selected, must not pass.
        await a.SendJsonAsync(MessageKind.Candidate, new { sdp = "unexpected" }, _ct);
        await RequeuedAsync(replay);

        var corrupt = await SeedAsync(2);
        await using var forged = await TicketsAsync(app, corrupt);
        await StartAsync(forged, corrupt);
        var elapsed = Task.Delay(250, _ct);
        var path = await ExchangeAsync(forged, 1, Route.Relay, race: false);
        var reports = Results(corrupt, [path]);
        reports[0] = reports[0] with { SentBytes = reports[0].SentBytes + 1 };
        await elapsed;
        await forged.Controls[0].SendJsonAsync(MessageKind.Progress, new ClusterProgress("inference", 1, 1, 0), _ct);
        await forged.Controls[0].SendJsonAsync(MessageKind.Completed, reports[0], _ct);
        await forged.Controls[1].SendJsonAsync(MessageKind.Completed, reports[1], _ct);
        await RequeuedAsync(corrupt);

        foreach (bool flood in new[] { false, true })
        {
            var invalid = await SeedAsync(1, tokens: 64);
            await using var stream = await TicketsAsync(app, invalid);
            await StartAsync(stream, invalid);
            try
            {
                for (int i = 1; i <= (flood ? 64 : 2); i++)
                    await stream.Controls[0].SendJsonAsync(MessageKind.Progress,
                        new ClusterProgress("inference", flood ? i : 1, 64, 0), _ct);
            }
            catch (WebSocketException) { /* The server can close before the burst ends. */ }
            await RequeuedAsync(invalid);
        }
        await app.StopAsync(_ct);
        Console.WriteLine("PASS no renegotiation, forged byte receipts or replayed/flooded progress, no partial credit.");
    }

    private async Task QuotaAsync()
    {
        var limits = Limits(relay: 0);
        limits.MaxHourlyRelayMiB = 1;
        var clock = new TestClock();
        var quota = new RelayQuota(Options.Create(limits), clock);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            try { quota.Charge(65536); return true; }
            catch (IOException) { return false; }
        }, _ct)));
        Require(attempts.Count(accepted => accepted) == 16);
        clock.Advance(3600);
        quota.Charge(1048576);

        var group = await SeedAsync(2);
        await using var app = await HostAsync(limits);
        await using var session = await TicketsAsync(app, group);
        await StartAsync(session, group);
        await using var leader = Present(await session.TryConnectAsync(0, 1, _ct));
        await using var peer = Present(await session.TryConnectAsync(1, 1, _ct));
        await HelloAsync(leader, peer, group.Job.TaskId, 1, false);
        // No relay allowance remains, even for an empty Finish frame. Only direct links may proceed.
        await RequeuedAsync(group);
        await app.StopAsync(_ct);
        Console.WriteLine("PASS zero relay, concurrent hourly budget and rollover.");
    }
}
