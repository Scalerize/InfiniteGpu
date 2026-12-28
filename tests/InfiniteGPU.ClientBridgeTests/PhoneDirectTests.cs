using InfiniteGPU.MobileProvider;
using InfiniteGPU.Peer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// The provider and native channel run locally. No Android capability is added to the test PC's offer.
public sealed class PhoneDirectHub(PhoneTestState fixture, PhoneDirectHub.Exchange exchange) : Hub
{
    public sealed class Exchange
    {
        public readonly TaskCompletionSource<string> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? Offer;
        public int Claims;
    }

    public string? ClaimRegionOutput(Guid task, Guid lease)
    {
        Interlocked.Increment(ref exchange.Claims);
        return task == fixture.Request.Subtask.TaskId && lease == fixture.Request.LeaseId &&
            fixture.Uploads == 1 && fixture.Expected.AsSpan().SequenceEqual(fixture.Uploaded)
            ? Interlocked.Exchange(ref exchange.Offer, null) : null;
    }

    public bool AnswerRegionOutput(Guid task, Guid lease, string answer) =>
        task == fixture.Request.Subtask.TaskId && lease == fixture.Request.LeaseId && exchange.Answer.TrySetResult(answer);
}

internal static partial class PhoneProviderTests
{
    internal static async Task DirectAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        var ct = limit.Token;
        var fixture = new PhoneTestState();
        var lease = Lease(fixture);
        var offer = Resources.Offer(Preferences);
        var resources = lease.Subtask.ResourceRequirements;
        var exchange = new PhoneDirectHub.Exchange();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSignalR();
        builder.Services.AddSingleton(exchange);
        builder.Services.AddSingleton(fixture);
        await using var app = builder.Build();
        app.MapHub<PhoneDirectHub>("/taskhub");
        await app.StartAsync(ct);
        try
        {
            var api = new Uri(app.Urls.Single());
            await using var hub = new HubConnectionBuilder().WithUrl(new Uri(api, "/taskhub")).Build();
            await hub.StartAsync(ct);
            using var http = new HttpClient(new TestStore(fixture)) { BaseAddress = api };
            foreach (var reduced in new[]
            {
                offer with { AvailableRamBytes = resources.RamBytes - 1 },
                offer with { AvailableDiskBytes = resources.DiskBytes - 1 },
                offer with { CpuCoreCount = 0 }
            })
            {
                var now = RegionWorker.Intersect(offer, reduced);
                var execution = new PortableExecution(new MobileArtifacts(http, "test-token", fixture.Storage), new LocalKernel());
                await Reject<InvalidDataException>(() => execution.ExecuteAsync(lease, "owner", now, ct));
            }
            Check(fixture.Downloads == 0 && fixture.Uploads == 0);
            Check(!RegionWorker.Intersect(offer, offer with { DirectRegions = true }).DirectRegions);
            Check(!RegionWorker.Intersect(offer with { DirectRegions = true }, offer).DirectRegions);
            Console.WriteLine("PASS lost RAM, disk or CPU blocks phone execution before any transfer. Both direct grants required.");

            using var desktop = new DirectOffer();
            exchange.Offer = await desktop.CreateAsync(ct);
            using (var denied = new PhoneDirect(hub, lease, () => false))
                await denied.SendAsync(lease, fixture.Expected, ct);
            var job = lease.Subtask;
            var grant = job.ExecutionSpec;
            var expired = lease with { Subtask = job with { ExecutionSpec = grant with
                { RegionReuse = grant.RegionReuse with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1) } } } };
            using (var late = new PhoneDirect(hub, expired, () => true))
                await late.SendAsync(expired, fixture.Expected, ct);
            using var provider = new PhoneDirect(hub, lease, () => true);
            await provider.SendAsync(lease with { LeaseId = Guid.NewGuid() }, fixture.Expected, ct);
            Check(exchange.Claims == 0 && !exchange.Answer.Task.IsCompleted);

            var files = new MobileArtifacts(http, "test-token", fixture.Storage, provider);
            var portable = new PortableExecution(files, new LocalKernel());
            var work = portable.ExecuteAsync(lease, "owner", offer, ct);
            if (await Task.WhenAny(work, exchange.Answer.Task) == work) await work;
            Check(exchange.Answer.Task.IsCompletedSuccessfully);
            await using var peer = await desktop.OpenAsync(await exchange.Answer.Task, ct);
            byte[]? received = null;
            var read = RegionOutputReader.ReadAsync(peer, [fixture.Expected.Length], (_, bytes) => received = bytes,
                () => true, ct);
            var result = await work;
            await provider.FinishAsync(ct);
            await read;
            Check(result.LeaseId == lease.LeaseId && fixture.Uploads == 1 && exchange.Claims == 1 &&
                fixture.Expected.AsSpan().SequenceEqual(received) && fixture.Expected.AsSpan().SequenceEqual(fixture.Uploaded));
            Console.WriteLine("PASS C# phone Conv output stored before native WebRTC, one exact NPY, denied/expired/foreign claims blocked.");

            // After a lost or refused offer the authenticated storage receipt remains authoritative.
            using var fallback = new PhoneDirect(hub, lease, () => true);
            var storage = new MobileArtifacts(http, "test-token", fixture.Storage, fallback);
            var receipt = await storage.UploadAsync(lease, "t2", fixture.Expected, ct);
            Check(fixture.Uploads == 2 && exchange.Claims == 2 && receipt.FileUrl == fixture.Receipt);
            Console.WriteLine("PASS missing direct offer preserves the canonical phone upload receipt.");
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}
