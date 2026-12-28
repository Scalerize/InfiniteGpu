using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Peer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace InfiniteGPU.PeerTests;

public sealed class RegionDeliveryTests
{
    public sealed class Exchange
    {
        public readonly Guid Quote = Guid.NewGuid(), TaskId = Guid.NewGuid(), Lease = Guid.NewGuid();
        public string? Offer;
        public readonly TaskCompletionSource<string?> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // The production broker's lease and identity queries are exercised separately in DispatchTests.
    public sealed class LocalSignaling(Exchange session) : Hub
    {
        public bool OpenRegionOutput(Guid quote, Guid task, string offer) =>
            quote == session.Quote && task == session.TaskId && DirectPacket.ValidRegionDescription(offer) &&
            Interlocked.CompareExchange(ref session.Offer, offer, null) == null;

        public Task<string?> WaitRegionOutput(Guid task) => task == session.TaskId
            ? session.Answer.Task.WaitAsync(Context.ConnectionAborted) : Task.FromResult<string?>(null);

        public string? ClaimRegionOutput(Guid task, Guid lease) =>
            task == session.TaskId && lease == session.Lease ? session.Offer : null;

        public bool AnswerRegionOutput(Guid task, Guid lease, string answer) =>
            task == session.TaskId && lease == session.Lease && session.Answer.TrySetResult(answer);
    }

    [Fact]
    public async Task DesktopOptInAndRevocationControlDirectDeliveryOverLoopbackSignaling()
    {
        var session = new Exchange();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton(session);
        builder.Services.AddSignalR();
        await using var app = builder.Build();
        app.MapHub<LocalSignaling>("/taskhub");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var ct = limit.Token;
        await app.StartAsync(ct);
        try
        {
            bool enabled = false;
            var origin = new Uri(app.Urls.Single());
            var result = new byte[16384 + 23];
            new Random(12).NextBytes(result);
            Assert.Null(await RegionDelivery.BeginAsync(origin, () => "local", () => enabled,
                session.Quote, session.TaskId, [result.Length], ct));
            Assert.Null(session.Offer);
            enabled = true;
            int credentials = 0;
            Assert.Null(await RegionDelivery.BeginAsync(origin, () => { ++credentials; return "local"; }, () => enabled,
                session.Quote, session.TaskId, [DirectPacket.MaximumRegionBytes, 1], ct));
            Assert.Equal(0, credentials);
            Assert.Null(session.Offer);
            await using var active = await RegionDelivery.BeginAsync(origin, () => "local", () => enabled,
                session.Quote, session.TaskId, [result.Length, 10, 4], ct);
            Assert.NotNull(active);
            await using var provider = new HubConnectionBuilder().WithUrl(new Uri(origin, "/taskhub")).Build();
            await provider.StartAsync(ct);
            var offer = await provider.InvokeAsync<string?>(DirectPacket.Claim, session.TaskId, session.Lease, ct);
            Assert.NotNull(offer);
            using var phone = new RegionAnswer();
            var answer = await phone.AnswerAsync(offer, ct);
            Assert.True(await provider.InvokeAsync<bool>(DirectPacket.Answer, session.TaskId, session.Lease, answer, ct));
            await phone.OpenAsync(ct);
            await phone.SendAsync(result, ct);
            await phone.SendAsync(new byte[10], ct);
            await phone.SendAsync(new byte[4], ct);
            await phone.FinishAsync(ct);
            Assert.Equal(result, active.Take(0));
            Assert.Null(active.Take(0));
            enabled = false;
            Assert.Null(active.Take(1));
            enabled = true;
            Assert.Null(active.Take(1));
            Assert.Null(active.Take(2));
        }
        finally { await app.StopAsync(CancellationToken.None); }
    }
}
