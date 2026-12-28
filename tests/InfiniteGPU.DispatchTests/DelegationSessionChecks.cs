using InfiniteGPU.Backend.Features.Delegation.Domain;

namespace InfiniteGPU.DispatchTests;

internal static class DelegationSessionChecks
{
    internal static void Run()
    {
        const string owner = "owner";
        var now = DateTimeOffset.UnixEpoch;
        var expires = now.AddSeconds(5);
        var quote = new SessionQuote(Guid.NewGuid(), owner, RunTarget.Mixed, new string('a', 64),
            "fixture", 0.125m, 1m, 12, 4, 2, 1024, TimeSpan.FromMinutes(1), now.AddSeconds(30));
        var call = new RegionCall(quote.SessionId, 1, RegionPhase.Forward, new string('b', 64),
            new string('c', 64), 3, 128, true);
        var output = new string('d', 64);
        var lease = new WorkerLease(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "provider", "one");
        var replacement = new WorkerLease(lease.SubtaskId, Guid.NewGuid(), Guid.NewGuid(), "provider2", "two");
        var own = new WorkerLease(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), owner, "home");
        DelegatedSession Open(SessionQuote terms) => Present(DelegatedSession.Open(terms, terms, owner, now));
        foreach (var altered in new[]
        {
            quote with { Target = RunTarget.Network }, quote with { ScopeSha256 = output },
            quote with { UnitPriceUsd = 0.2m }, quote with { MaxWireBytes = 2048 }, quote with { MaximumUsd = 2m },
            quote with { Duration = TimeSpan.FromDays(1) }
        }) Require(DelegatedSession.Open(quote, altered, owner, now) == null);
        Require(DelegatedSession.Open(quote, quote, "foreign", now) == null);
        Require(DelegatedSession.Open(quote, quote, owner, quote.ConsentBy) == null);
        var invalid = quote with { Target = RunTarget.Personal };
        Require(DelegatedSession.Open(invalid, invalid, owner, now) == null);

        var personal = Open(invalid with { MaximumUsd = 0, UnitPriceUsd = 0 });
        Require(personal.HeldUsd == 0 && personal.Reserve(call, lease, expires, now).Status == RegionStatus.Refused);
        var local = personal.Reserve(call, own, expires, now).State;
        Require(local.Accept(Present(local.Active), output, now) is { Status: RegionStatus.Accepted, DebitUsd: 0 });
        var network = Open(quote with { Target = RunTarget.Network });
        Require(network.Reserve(call, own, expires, now).Status == RegionStatus.Refused);
        var start = Open(quote);
        Require(start.HeldUsd == quote.MaximumUsd && start.Sweep(now).Status == RegionStatus.Idle);
        Require(start.Reserve(call with { SessionId = Guid.NewGuid() }, lease, expires, now).Status == RegionStatus.Refused);
        Require(start.Reserve(call with { Sequence = 2 }, lease, expires, now).Status == RegionStatus.Conflict);
        foreach (var excessive in new[] { call with { Units = 9 }, call with { MaxWireBytes = 1025 } })
            Require(start.Reserve(excessive, lease, expires, now) is { Status: RegionStatus.Exhausted, State.Revision: 0 });
        Require(start.Reserve(call with { Units = 13 }, own, expires, now).Status == RegionStatus.Exhausted);
        Require(start.Reserve(call, lease, now, now).Status == RegionStatus.Refused);
        var pending = start.Reserve(call, lease, expires, now).State;
        var first = Present(pending.Active);
        Require(pending.Reserve(call, lease, expires, now).Status == RegionStatus.Pending);
        Require(pending.Reserve(call with { Phase = RegionPhase.Backward }, lease, expires, now).Status == RegionStatus.Conflict);
        Require(pending.Close(SessionStop.Completed).Status == RegionStatus.Conflict);
        Require(pending.Accept(first with { Lease = replacement }, output, now).Status == RegionStatus.Stale);
        Require(pending.Accept(first, "invalid", now).Status == RegionStatus.Refused);
        Require(pending.Sweep(expires).Status == RegionStatus.Retry);
        Require(pending.Accept(first, output, expires).Status == RegionStatus.Retry);
        var lost = pending.Lost(first, now);
        Require(lost is { Status: RegionStatus.Retry, DebitUsd: 0, State.ReservedBytes: 128 });
        Require(lost.State.Reserve(call, lease, expires, now).Status == RegionStatus.Refused);
        Require(lost.State.Reserve(call with { InputsSha256 = output }, replacement, expires, now).Status == RegionStatus.Conflict);
        var retry = lost.State.Reserve(call, replacement, expires, now).State;
        var second = Present(retry.Active);
        Require(second.Number == 2 && retry.ReservedBytes == 256);
        Require(retry.Accept(first, output, now).Status == RegionStatus.Stale);
        Require(retry.Lost(second, now) is { State.Stop: SessionStop.Failed, DebitUsd: 0, ReleaseUsd: 1 });
        var paid = retry.Accept(second, output, now);
        Require(paid is { Status: RegionStatus.Accepted, DebitUsd: .375m, State.AcceptedUnits: 3, State.HeldUsd: .625m });
        var repeated = paid.State.Accept(second, output, now);
        Require(repeated is { Status: RegionStatus.Replay, DebitUsd: 0 } && repeated.Receipt == paid.Receipt);
        Require(paid.State.Reserve(call, own, expires, now).Receipt == paid.Receipt);
        Require(paid.State.Accept(first, output, now).Status == RegionStatus.Stale);
        Require(paid.State.Accept(second, call.RegionSha256, now).Status == RegionStatus.Stale);
        var again = paid.State.Reserve(call with { Sequence = 2 }, own, expires, now).State;
        var accepted = again.Accept(Present(again.Active), output, now);
        Require(accepted is { Status: RegionStatus.Accepted, DebitUsd: 0, State.AcceptedUnits: 6 });
        var closed = accepted.State.Close(SessionStop.Completed);
        Require(closed is { ReleaseUsd: .625m, State.HeldUsd: 0, State.DebitedUsd: .375m });
        Require(closed.State.Close(SessionStop.Canceled).ReleaseUsd == 0);
        Require(closed.State.Reserve(call, lease, expires, now).Receipt == paid.Receipt);
        Require(closed.State.Reserve(call with { Sequence = 3 }, lease, expires, now).Status == RegionStatus.Closed);
        foreach (var reason in new[] { SessionStop.InterpreterExited, SessionStop.Canceled })
        {
            var stopped = pending.Close(reason);
            Require(stopped.ReleaseUsd == 1m && stopped.State.Accept(first, output, now).Status == RegionStatus.Stale);
        }
        Require(pending.Sweep(pending.Deadline) is { State.Stop: SessionStop.Expired, ReleaseUsd: 1 });
        foreach (var unsafeCall in new[] { call with { Phase = RegionPhase.Update }, call with { Reproducible = false } })
        {
            var nonReplayable = start.Reserve(unsafeCall, lease, expires, now).State;
            Require(nonReplayable.Lost(Present(nonReplayable.Active), now) is { State.Stop: SessionStop.Failed, ReleaseUsd: 1 });
        }
        Console.WriteLine("OK delegated calls: consent, ceilings, destinations, expiry, retry, receipt replay and closure.");
    }
}
