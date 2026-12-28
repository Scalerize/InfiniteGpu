using System.Collections.Concurrent;
using InfiniteGPU.ClientBridge;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

internal static class PhoneSharingVetoTests
{
    internal static async Task RunAsync()
    {
        var responses = new ConcurrentQueue<Task<VerifiedIdentity>>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseKestrel().UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapGet("/api/auth/session", async () =>
        {
            if (!responses.TryDequeue(out var reply)) throw new InvalidOperationException("Unexpected verification.");
            return Results.Json(await reply.WaitAsync(TimeSpan.FromSeconds(10)));
        });
        await app.StartAsync();
        using var verifier = new SessionVerifier(new Uri(app.Urls.Single()), allowLoopbackDevelopment: true);
        var user = new ClientUser("owner", "Provider");
        string token = Guid.NewGuid().ToString("N");
        var store = new TestAccount { Record = new ClientSession(user, token) };
        await using var accounts = new ClientSessions(store, verifier, store);
        using var document = new BridgeDocument(new BridgeOrigin(new Uri("https://client.test/")),
            BridgeContract.Phone(DeviceOperatingSystem.Android, new Version(2, 0, 0, 0)));
        var allow = new VerifiedIdentity(user.Id, true);
        var deny = new VerifiedIdentity(user.Id, false);
        responses.Enqueue(Task.FromResult(allow));
        Check(await accounts.RestoreAsync(document) == store.Record && store.Starts == 1);

        int suspended = 0, disabled = 0;
        var pending = new TaskCompletionSource<VerifiedIdentity?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var late = new TaskCompletionSource<VerifiedIdentity>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string?> oldCheck;
        await using (var guard = new PhoneSharingGuard(user.Id, verifier.LastVerified, true,
            ct => pending.Task.WaitAsync(ct), () => suspended++, UnexpectedRevoke, store.Lifetime,
            disabled: () => disabled++))
        {
            guard.ObserveSession(verifier, token);
            responses.Enqueue(Task.FromResult(deny));
            await verifier.AccountAsync(Guid.NewGuid().ToString("N"), default);
            responses.Enqueue(Task.FromResult(new VerifiedIdentity("other", false)));
            await verifier.AccountAsync(token, default);
            Check(guard.SharingAllowed && suspended == 0 && disabled == 0);

            var oldPoll = guard.RefreshAsync(default);
            responses.Enqueue(Task.FromResult(deny));
            Check(await accounts.RestoreAsync(document) == store.Record && store.Starts == 1);
            Check(!guard.SharingAllowed && suspended == 1 && disabled == 1 && !store.Lifetime.IsCancellationRequested);
            pending.SetResult(allow);
            await oldPoll;
            Check(!guard.SharingAllowed);
            await guard.RefreshAsync(default);
            Check(guard.SharingAllowed);

            responses.Enqueue(Task.FromResult(deny));
            Check(await accounts.UpdateAsync(document, new SessionUpdate(1, user, token)));
            Check(!guard.SharingAllowed && suspended == 2 && disabled == 2 && store.Starts == 1);
            responses.Enqueue(Task.FromResult(allow));
            await verifier.AccountAsync(token, default);
            Check(!guard.SharingAllowed);

            responses.Enqueue(late.Task);
            oldCheck = verifier.AccountAsync(token, default);
        }

        // A new guard for the same credentials must not inherit a reply to the previous guard.
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(store.Lifetime);
        await using var fresh = new PhoneSharingGuard(user.Id, verifier.LastVerified, true,
            _ => Task.FromResult<VerifiedIdentity?>(allow), () => suspended++, UnexpectedRevoke, lifetime.Token,
            disabled: () => disabled++);
        fresh.ObserveSession(verifier, token);
        late.SetResult(deny);
        Check(await oldCheck == user.Id && verifier.LastVerified == allow);
        Check(fresh.SharingAllowed && suspended == 2 && disabled == 2);
        await lifetime.CancelAsync();
        responses.Enqueue(Task.FromResult(deny));
        await verifier.AccountAsync(token, default);
        Check(!fresh.SharingAllowed && suspended == 2 && disabled == 2 && responses.IsEmpty);
        Console.WriteLine("PASS phone sharing veto on restore and token reuse, late poll, account isolation and guard replacement.");
    }

    private static void UnexpectedRevoke() => throw new InvalidOperationException("Sharing veto revoked the account.");

    private static void Check(bool success, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!success) throw new InvalidOperationException($"Phone sharing veto check failed at line {line}.");
    }
}
