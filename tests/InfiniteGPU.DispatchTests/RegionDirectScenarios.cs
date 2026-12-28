using InfiniteGPU.Backend.Features.Delegation.Infrastructure;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private static string Description(string pair) =>
        "v=0\r\nm=application 4500 UDP/DTLS/SCTP webrtc-datachannel\r\na=fingerprint:sha-256 " +
        string.Join(':', Enumerable.Repeat(pair, 32)) + "\r\na=candidate:1 1 udp 2122260223 127.0.0.1 4555 typ host\r\n";

    private sealed class DirectPolicy : IOptionsMonitor<DispatchOptions>
    {
        public DispatchOptions CurrentValue { get; } = new();
        public DispatchOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<DispatchOptions, string?> listener) => null;
    }

    private sealed record DirectAttempts(RegionRendezvous Normal, RegionRendezvous Withdrawn,
        RegionRendezvous Sleeping, RegionRendezvous Completed, RegionRendezvous Disabled, TestClock SleepTime,
        DirectPolicy Policy);

    private async Task<DirectAttempts> OpenDirectRegionAsync(AppDbContext db, Guid quote, Guid task)
    {
        var policy = new DirectPolicy();
        var broker = new RegionRendezvous(database.Clock, policy);
        string offer = Description("12");
        Require(!await broker.OpenAsync(db, Requester, "sender", quote, task, offer, _ct));
        policy.CurrentValue.PhoneSharingEnabled = true;
        Require(!await broker.OpenAsync(db, Other, "sender", quote, task, offer, _ct));
        Require(!await broker.OpenAsync(db, Requester, "sender", quote, task, "invalid", _ct));
        using (var disconnect = CancellationTokenSource.CreateLinkedTokenSource(_ct))
        {
            Require(await broker.OpenAsync(db, Requester, "sender", quote, task, offer, disconnect.Token));
            var pending = broker.WaitAsync(db, Requester, "sender", task, _ct);
            await disconnect.CancelAsync();
            Require(await pending.WaitAsync(TimeSpan.FromSeconds(2), _ct) == null);
        }
        Require(await broker.OpenAsync(db, Requester, "sender", quote, task, offer, _ct));
        Require(!await broker.OpenAsync(db, Requester, "other", quote, task, offer, _ct));
        Require(await broker.WaitAsync(db, Other, "sender", task, _ct) == null &&
            await broker.WaitAsync(db, Requester, "other", task, _ct) == null);
        // Independent instances isolate the delivery races without spending additional grants.
        var clock = new TestClock();
        var attempts = new DirectAttempts(broker, new(database.Clock, policy), new(clock, policy),
            new(database.Clock, policy), new(database.Clock, policy), clock, policy);
        foreach (var other in new[] { attempts.Withdrawn, attempts.Sleeping, attempts.Completed, attempts.Disabled })
            Require(await other.OpenAsync(db, Requester, "sender", quote, task, offer, _ct));
        return attempts;
    }

    private async Task CheckDirectRegionAsync(TaskAssignmentService service, DirectAttempts attempts,
        WorkerConnection phone, Guid task, WorkerLease lease)
    {
        var broker = attempts.Normal;
        var trace = new SqlTrace { CaptureSelectTag = "Direct.Lease" };
        await using var db = database.Open(trace);
        string answer = Description("34");
        var id = lease.LeaseId;
        Require(await broker.ClaimAsync(db, phone, task, id, _ct) == null);
        Require(await service.UpdateProgressAsync(lease, 5, _ct) != null);
        var denied = phone with { Capabilities = Present(phone.Capabilities) with { DirectRegions = false } };
        Require(await broker.ClaimAsync(db, denied, task, id, _ct) == null);
        Require(await broker.ClaimAsync(db, phone, task, Guid.NewGuid(), _ct) == null);
        Require(!await broker.AnswerAsync(db, phone, task, id, answer, _ct));
        await DirectGrantChangesAsync(db, broker, phone, task, id);
        trace.Reset();
        Require(await broker.ClaimAsync(db, phone, task, id, _ct) == Description("12"));
        Require(trace.Statements is [var sql] && sql.Contains("[LastConnectionId]") && sql.Contains("[LastTaskId]") &&
            !sql.Contains("[Params]") && !sql.Contains("[UnitPrice]"));
        await trace.InspectPlanAsync("Region direct lease", db, _ct);
        Require(await broker.ClaimAsync(db, phone, task, id, _ct) == null);
        Require(!await broker.AnswerAsync(db, phone, task, id, "malformed", _ct));
        Require(!await broker.AnswerAsync(db, phone, task, Guid.NewGuid(), answer, _ct));
        Require(!await broker.AnswerAsync(db, denied, task, id, answer, _ct));
        Require(await broker.AnswerAsync(db, phone, task, id, answer, _ct));
        Require(!await broker.AnswerAsync(db, phone, task, id, answer, _ct));
        trace.Reset();
        Require(await broker.WaitAsync(db, Requester, "sender", task, _ct) == answer);
        Require(trace.Statements is [var released] && released.Contains("[LastConnectionId]") &&
            released.Contains("[LastTaskId]") && released.Contains("[ReleasedAtUtc]"));
        Require(await broker.WaitAsync(db, Requester, "sender", task, _ct) == null);
        foreach (var other in new[] { attempts.Withdrawn, attempts.Sleeping, attempts.Completed, attempts.Disabled })
        {
            Require(await other.ClaimAsync(db, phone, task, id, _ct) == Description("12"));
            Require(await other.AnswerAsync(db, phone, task, id, answer, _ct));
        }
        LiveWorkers.Register(denied);
        try { Require(await attempts.Withdrawn.WaitAsync(db, Requester, "sender", task, _ct) == null); }
        finally { LiveWorkers.Register(phone); }
        Require(await attempts.Withdrawn.WaitAsync(db, Requester, "sender", task, _ct) == null);
        attempts.Policy.CurrentValue.PhoneSharingEnabled = false;
        Require(await attempts.Disabled.WaitAsync(db, Requester, "sender", task, _ct) == null);
        attempts.Policy.CurrentValue.PhoneSharingEnabled = true;
        Require(await attempts.Disabled.WaitAsync(db, Requester, "sender", task, _ct) == null);
        Console.WriteLine("PASS live server veto blocks new direct offers and invalidates queued answers before device sweep.");
        // Suspend the wall clock while timers remain parked. No SQL or SDP may escape after the deadline.
        attempts.SleepTime.Advance(20);
        trace.Reset();
        Require(await attempts.Sleeping.WaitAsync(db, Requester, "sender", task, _ct) == null);
        Require(trace.Statements.Length == 0);
        Console.WriteLine("PASS direct region signaling, owner, consent, active lease, connection, single-use response.");
    }
}
