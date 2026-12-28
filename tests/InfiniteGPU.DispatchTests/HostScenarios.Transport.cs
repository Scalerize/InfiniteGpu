using System.Net;
using System.Net.WebSockets;
using System.Threading.Channels;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;
using InfiniteGPU.Backend.Shared.Hubs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private async Task BrowserChecksAsync(WebApplication app, HttpClient http)
    {
        const string android = "https://appassets.androidplatform.net";
        const string imitation = android + ".example.invalid";
        foreach (var (path, origin, allowed, credentials) in new[]
        {
            ("/api/tasks/network-stats", Metrics, true, false), ("/api/tasks/network-stats", Browser, false, false),
            (TopUp, Browser, true, true), ("/taskhub/negotiate", Browser, true, true),
            ("/taskhub/negotiate", android, true, true), ("/taskhub/negotiate", imitation, false, false),
            ("/api/finance/summary", android, true, true),
            (TopUp, Untrusted, false, false), (TopUp, Metrics, false, false)
        })
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, path);
            request.Headers.Add("Origin", origin);
            bool read = path.EndsWith("stats", StringComparison.Ordinal) || path.EndsWith("summary", StringComparison.Ordinal);
            request.Headers.Add("Access-Control-Request-Method", read ? "GET" : "POST");
            using var response = await http.SendAsync(request, _ct);
            Require(response.StatusCode == HttpStatusCode.NoContent);
            var headers = response.Headers;
            Require(headers.Contains("Access-Control-Allow-Origin") == allowed);
            if (allowed) Require(headers.GetValues("Access-Control-Allow-Origin").Single() == origin);
            Require(headers.Contains("Access-Control-Allow-Credentials") == credentials);
        }
        var token = Jwt(app, Buyer);
        using (var anonymous = await HostRequestAsync(http, TopUp, null, new { }))
            Require(anonymous.StatusCode == HttpStatusCode.Unauthorized && anonymous.Headers.Location == null);
        using (var key = await HostRequestAsync(http, TopUp, ApplicationKey, new { }))
            Require(key.StatusCode == HttpStatusCode.Unauthorized);
        using (var badOrigin = await HostRequestAsync(http, TopUp, token, new { amount = 5, requestId = Guid.NewGuid() }, Untrusted))
            Require(badOrigin.StatusCode == HttpStatusCode.Forbidden);
        using (var summary = await HostRequestAsync(http, "/api/finance/summary", token, origin: android))
            Require(summary.StatusCode == HttpStatusCode.OK);
        foreach (var path in new[] { TopUp, $"{TopUp}/{Guid.NewGuid():D}/confirm", "/api/finance/connect", Payout })
        {
            using var refused = path == "/api/finance/connect"
                ? await HostRequestAsync(http, path, token, new { country = "FR" }, android)
                : await HostRequestAsync(http, path, token, new { amount = 5, requestId = Guid.NewGuid() }, android);
            Require(refused.StatusCode == HttpStatusCode.Forbidden,
                $"Expected 403 for Android payment route {path}, got {(int)refused.StatusCode}.");
        }
        using (var jwt = await HostRequestAsync(http, "/v1/models", token))
            Require(jwt.StatusCode == HttpStatusCode.Unauthorized);
        using (var key = await HostRequestAsync(http, "/v1/models", ApplicationKey))
            Require(key.StatusCode == HttpStatusCode.OK);
        foreach (var (origin, other, expected) in new[]
        {
            (Untrusted, false, HttpStatusCode.Forbidden), (Browser, true, HttpStatusCode.Unauthorized),
            (android, false, HttpStatusCode.SwitchingProtocols), (imitation, false, HttpStatusCode.Forbidden),
            (Browser, false, HttpStatusCode.SwitchingProtocols)
        })
        {
            using var socket = new ClientWebSocket();
            socket.Options.Proxy = null;
            socket.Options.SetRequestHeader("Origin", origin);
            if (other) socket.Options.SetRequestHeader("Authorization", "Bearer " + Jwt(app, Provider));
            socket.Options.CollectHttpResponseDetails = true;
            var url = new UriBuilder(Present(http.BaseAddress))
            {
                Scheme = "ws", Path = "/taskhub", Query = "access_token=" + token
            }.Uri;
            try { await socket.ConnectAsync(url, _ct); }
            catch (WebSocketException) when (expected != HttpStatusCode.SwitchingProtocols) { }
            Require(socket.HttpStatusCode == expected, $"Unexpected origin handling {socket.HttpStatusCode}.");
            socket.Abort();
        }
        Console.WriteLine("PASS exact desktop and Android CORS, read-only Android balance, four rejected writes, Bearer isolation and WebSocket origins.");
    }

    private static HubConnection Socket(WebApplication app, string owner, string device, string stamp = InitialStamp) =>
        new HubConnectionBuilder().WithUrl(new Uri(new Uri(app.Urls.Single()), $"/taskhub?deviceIdentifier={device}"),
            options =>
            {
                options.Transports = HttpTransportType.WebSockets;
                options.AccessTokenProvider = () => Task.FromResult<string?>(Jwt(app, owner, stamp));
                options.WebSocketConfiguration = ws => ws.Proxy = null;
            }).Build();

    private async Task SessionChecksAsync(WebApplication app, HttpClient http)
    {
        var sockets = app.Services.GetRequiredService<SocketSessions>();
        await using var a = Socket(app, Provider, "passive-1");
        await using var b = Socket(app, Provider, "passive-2");
        await using var c = Socket(app, Other, "passive-3");
        var closed = Channel.CreateUnbounded<HubConnection>();
        foreach (var socket in new[] { a, b, c })
            socket.Closed += _ => { closed.Writer.TryWrite(socket); return Task.CompletedTask; };
        await a.StartAsync(_ct);
        await a.InvokeAsync("ObserveAvailableTasks", _ct);
        database.Sql.Reset();
        await sockets.VerifyAsync(_ct);
        Require(database.Sql.Statements.Count(q => q.Contains("[SecurityStamp]")) == 1);
        await Task.WhenAll(b.StartAsync(_ct), c.StartAsync(_ct));
        await Task.WhenAll(new[] { b, c }.Select(s => s.InvokeAsync(
            "ObserveAvailableTasks", _ct)));
        await using var db = database.Open();
        Require(await db.Users.Where(u => u.Id == Other).ExecuteUpdateAsync(setters =>
            setters.SetProperty(u => u.IsActive, false), _ct) == 1);
        using (var denied = await HostRequestAsync(http, "/api/finance/summary", Jwt(app, Other)))
            Require(denied.StatusCode == HttpStatusCode.Unauthorized);
        database.Sql.Reset();
        await sockets.VerifyAsync(_ct);
        Require(database.Sql.Statements.Count(q => q.Contains("[SecurityStamp]")) == 1);
        Require(await closed.Reader.ReadAsync(_ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), _ct) == c);
        Require(await db.Users.Where(u => u.Id == Provider).ExecuteUpdateAsync(setters =>
            setters.SetProperty(u => u.SecurityStamp, "after-reset"), _ct) == 1);
        app.Services.GetRequiredService<IJwtSessionCache>().Invalidate(Provider);
        var remaining = new HashSet<HubConnection>();
        for (int i = 0; i < 2; i++)
            remaining.Add(await closed.Reader.ReadAsync(_ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), _ct));
        Require(remaining.SetEquals([a, b]));
        Console.WriteLine("PASS three passive sessions in one SQL read, disabled account and both sockets of a reset account closed.");
    }

    private async Task HostDispatchAsync(WebApplication app)
    {
        await using var left = Socket(app, Provider, "real-left", "after-reset");
        await using var right = Socket(app, Provider, "real-right", "after-reset");
        var grants = Channel.CreateUnbounded<(HubConnection Worker, ExecutionRequestedDto Work)>();
        foreach (var worker in new[] { left, right })
            worker.On<ExecutionRequestedDto>("OnExecutionRequested", work => { grants.Writer.TryWrite((worker, work)); });
        await Task.WhenAll(left.StartAsync(_ct), right.StartAsync(_ct));
        await Task.WhenAll(left.InvokeAsync("JoinProfiledTasks", Hardware(), _ct),
            right.InvokeAsync("JoinProfiledTasks", Hardware(), _ct));
        Require(TaskHub.GetConnectedNodesCount() == 2);
        await using var db = database.Open();
        var job = await OneAsync(db);

        async Task ClaimAsync(HubConnection client)
        {
            try { await client.InvokeAsync("AcceptSubtask", job.Id, _ct); }
            catch (HubException) { }
        }
        await Task.WhenAll(ClaimAsync(left), ClaimAsync(right),
            left.InvokeAsync("BroadcastAvailableTasks", _ct), right.InvokeAsync("BroadcastAvailableTasks", _ct));
        var grant = await grants.Reader.ReadAsync(_ct).AsTask().WaitAsync(TimeSpan.FromSeconds(8), _ct);
        Require(grant.Work.Subtask.Id == job.Id && grant.Work.LeaseId != Guid.Empty);
        var lease = new WorkerLease(job.Id, grant.Work.LeaseId, grant.Work.Subtask.DeviceId!.Value,
            Provider, grant.Worker.ConnectionId);
        await grant.Worker.InvokeAsync("ReportLeaseProgress", job.Id, lease.LeaseId, 20, _ct);
        await Task.Delay(350, _ct);
        var result = Result(lease, 0.25);
        await grant.Worker.InvokeAsync("SubmitResult", result, _ct);
        await grant.Worker.InvokeAsync("SubmitResult", result, _ct);
        Require(!grants.Reader.TryRead(out _));
        Require(await TestQueries.State(db, job.Id, _ct) is { Leases: 1, LiveLeases: 0, Earnings: 1, Debits: 1 });
        Console.WriteLine("PASS two JWT WebSocket claims versus background reservation, one active lease and one settlement.");

        var revoked = await OneAsync(db);
        await left.InvokeAsync("BroadcastAvailableTasks", _ct);
        grant = await grants.Reader.ReadAsync(_ct).AsTask().WaitAsync(TimeSpan.FromSeconds(8), _ct);
        Require(grant.Work.Subtask.Id == revoked.Id);
        var inactive = new WorkerLease(revoked.Id, grant.Work.LeaseId, grant.Work.Subtask.DeviceId!.Value,
            Provider, grant.Worker.ConnectionId);
        Require(await db.Users.Where(u => u.Id == Requester).ExecuteUpdateAsync(setters =>
            setters.SetProperty(u => u.IsActive, false), _ct) == 1);
        await ThrowsAsync<HubException>(() => grant.Worker.InvokeAsync(
            "ReportLeaseProgress", revoked.Id, inactive.LeaseId, 20, _ct));
        await ThrowsAsync<HubException>(() => grant.Worker.InvokeAsync("SubmitResult", Result(inactive, 0.25), _ct));
        Require(await TestQueries.State(db, revoked.Id, _ct) is { Leases: 1, LiveLeases: 1, Earnings: 0, Debits: 0 });
        Console.WriteLine("PASS requester disabled mid-execution cannot renew or settle a work item.");
    }
}
