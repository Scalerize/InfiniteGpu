using System.Net;
using System.Net.WebSockets;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Transport;
using Microsoft.AspNetCore.Builder;

namespace InfiniteGPU.ExecutionTests;

internal sealed partial class BrokerScenarios
{
    private enum Route { Relay, Direct, Fallback }
    private sealed record Exchange(Route Route, long Sent, long Received);

    private sealed class Session(Uri url, LanguageTicketDto[] tickets) : IAsyncDisposable
    {
        internal readonly List<SocketChannel> Controls = [];
        internal readonly List<WorkerAssignment> Assignments = [];

        internal async Task<SocketChannel?> TryConnectAsync(int index, int? target, CancellationToken ct)
        {
            Require(url.IsLoopback);
            var endpoint = new UriBuilder(url)
            {
                Scheme = "ws", Path = target == null ? ClusterProtocol.Session : ClusterProtocol.Link + target
            }.Uri;
            var client = new ClientWebSocket();
            client.Options.Proxy = null;
            client.Options.CollectHttpResponseDetails = true;
            client.Options.SetRequestHeader(ClusterProtocol.Header, tickets[index].Ticket);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await client.ConnectAsync(endpoint, timeout.Token);
                return new SocketChannel(client, TimeSpan.FromSeconds(5), ClusterProtocol.ControlBytes);
            }
            catch (WebSocketException) when (client.HttpStatusCode == HttpStatusCode.Forbidden)
            {
                client.Dispose();
                return null;
            }
            catch { client.Dispose(); throw; }
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var channel in Controls) await channel.DisposeAsync();
        }
    }

    private async Task<Session> TicketsAsync(WebApplication app, Group group)
    {
        var broker = app.Services.GetRequiredService<ExecutionBroker>();
        var tickets = await Task.WhenAll(group.Leases.Select(l => JoinAsync(broker, l)));
        return new Session(new Uri(app.Urls.Single()), tickets);
    }

    private async Task StartAsync(Session session, Group group, bool race = false)
    {
        await ConnectAsync(session, group, race);
        await BeginAsync(session, group);
    }

    private async Task ConnectAsync(Session session, Group group, bool race = false,
        string expectedPrompt = "private synthetic text")
    {
        for (int i = 0; i < group.Leases.Length; i++)
        {
            var attempts = race && i == 0 ? 8 : 1;
            var results = await Task.WhenAll(Enumerable.Range(0, attempts).Select(_ => session.TryConnectAsync(i, null, _ct)));
            var channel = results.OfType<SocketChannel>().Single();
            session.Controls.Add(channel);
            var assignment = (await channel.ReceiveAsync(ClusterProtocol.ControlBytes, _ct))
                .Read<WorkerAssignment>(MessageKind.Assignment);
            Require(assignment.Index == i && assignment.SubtaskId == group.Leases[i].SubtaskId &&
                assignment.Job.TaskId == group.Job.TaskId && assignment.Prompt == (i == 0 ? expectedPrompt : null));
            session.Assignments.Add(assignment);
        }
        Require(await session.TryConnectAsync(0, 1, _ct) == null);
    }

    private async Task BeginAsync(Session session, Group group, int? positions = null)
    {
        for (int i = 0; i < session.Controls.Count; i++)
        {
            var assignment = session.Assignments[i];
            var tensors = WeightLayout.ForStage(group.Job.Model.Config.Shape, assignment.Definition.Layers,
                group.Job.Workload.ReturnToEmbedding).ToArray();
            var ready = new WorkerReady(tensors.Sum(t => t.Elements * 4), 0, tensors.Length, 8L << 20, i + 1,
                0, i == 0 ? group.Job.MaxNewTokens * group.Job.SequenceCount : 0)
            {
                InputPositions = i == 0 ? positions ?? group.Job.SequenceCount : 0
            };
            await session.Controls[i].SendJsonAsync(MessageKind.Ready, ready, _ct);
        }
        foreach (var control in session.Controls) (await control.ReceiveAsync(0, _ct)).Ensure(MessageKind.Begin);
    }

    private async Task<Exchange> ExchangeAsync(Session session, int target, Route route, bool race)
    {
        var ct = _ct;
        var job = session.Assignments[0].Job;
        var attempts = race ? 8 : 1;
        var results = await Task.WhenAll(Enumerable.Range(0, attempts).Select(_ => session.TryConnectAsync(0, target, ct)));
        await using var a = results.OfType<SocketChannel>().Single();
        await using var b = Present(await session.TryConnectAsync(target, target, ct));
        await HelloAsync(a, b, job.TaskId, target, route != Route.Relay);
        var activation = new float[job.Model.Config.HiddenSize];
        byte[][] requests =
        [
            DecoderCodec.Encode(new DecoderRequest(DecoderOp.Decode, job.TaskId, Activations: activation)),
            DecoderCodec.Encode(new DecoderRequest(DecoderOp.Release, job.TaskId))
        ];
        byte[][] replies =
        [
            DecoderCodec.Encode(target < job.Layers.Length - 1 || job.Workload.ReturnToEmbedding
                ? new DecoderReply(Activations: activation) : new DecoderReply(TokenId: 7)),
            DecoderCodec.Encode(new DecoderReply())
        ];
        if (job.Layers[target].Slice is { } slice)
        {
            var packets = new List<DecoderRequest>();
            if (slice.Heads != 0)
                packets.Add(new(DecoderOp.TensorAttention, job.TaskId, Activations: activation));
            packets.Add(new(DecoderOp.TensorFeedForward, job.TaskId, Activations: activation));
            if (slice.TokenCount > 0) packets.Add(new(DecoderOp.TensorProject, job.TaskId, 1, Activations: activation));
            packets.Add(new(DecoderOp.Release, job.TaskId));
            var definition = session.Assignments[target].Definition;
            foreach (var packet in packets) DecoderPayload.ValidateFollower(definition, packet);
            requests = packets.Select(p => DecoderCodec.Encode(p)).ToArray();
            replies = packets.Select(p => DecoderCodec.Encode(p.Op switch
            {
                DecoderOp.Release => new DecoderReply(),
                DecoderOp.TensorProject => new DecoderReply(TokenId: slice.FirstToken),
                _ => new DecoderReply(Activations: activation)
            })).ToArray();
        }

        if (route != Route.Relay)
        {
            // Simulate only the two authenticated signaling endpoints. No STUN or native peer is opened.
            var direct = route == Route.Direct;
            var candidate = new { sdp = direct ? "v=0\r\nm=application 9 UDP/DTLS/SCTP webrtc-datachannel\r\na=fingerprint:sha-256 00:11" : null };
            await a.SendJsonAsync(MessageKind.Candidate, candidate, ct);
            (await b.ReceiveAsync(65536, ct)).Ensure(MessageKind.Candidate);
            await b.SendJsonAsync(MessageKind.Candidate, candidate, ct);
            (await a.ReceiveAsync(65536, ct)).Ensure(MessageKind.Candidate);
            await a.SendJsonAsync(MessageKind.Negotiate, new { connected = direct }, ct);
            await b.SendJsonAsync(MessageKind.Negotiate, new { connected = direct }, ct);
            (await a.ReceiveAsync(512, ct)).Ensure(MessageKind.Negotiate);
            (await b.ReceiveAsync(512, ct)).Ensure(MessageKind.Negotiate);
            if (direct)
            {
                await a.SendAsync(MessageKind.Direct, default, ct);
                await b.SendAsync(MessageKind.Direct, default, ct);
                (await a.ReceiveAsync(0, ct)).Ensure(MessageKind.Direct);
                (await b.ReceiveAsync(0, ct)).Ensure(MessageKind.Direct);
                return new Exchange(Route.Direct, requests.Sum(x => x.Length + PeerLink.DirectHeader),
                    replies.Sum(x => x.Length + PeerLink.DirectHeader));
            }
        }

        for (int call = 0; call < requests.Length; call++)
        {
            await a.SendAsync(MessageKind.Execute, requests[call], ct);
            var request = await b.ReceiveAsync(job.FrameLimit, ct);
            Require(request.Kind == MessageKind.Execute && request.Body.SequenceEqual(requests[call]));
            await b.SendAsync(MessageKind.Result, replies[call], ct);
            var reply = await a.ReceiveAsync(job.FrameLimit, ct);
            Require(reply.Kind == MessageKind.Result && reply.Body.SequenceEqual(replies[call]));
        }
        long sentBeforeFinish = a.SentBytes;
        await a.SendAsync(MessageKind.Finish, default, ct);
        (await b.ReceiveAsync(0, ct)).Ensure(MessageKind.Finish);
        Require(a.SentBytes == b.ReceivedBytes && a.ReceivedBytes == b.SentBytes);
        return new Exchange(route, sentBeforeFinish, a.ReceivedBytes);
    }

    private async Task HelloAsync(IMessageChannel a, IMessageChannel b, Guid job, int target, bool direct)
    {
        await a.SendJsonAsync(MessageKind.Negotiate, new PeerHello(ClusterProtocol.Version, 0, job, direct), _ct);
        await b.SendJsonAsync(MessageKind.Negotiate, new PeerHello(ClusterProtocol.Version, target, job, direct), _ct);
        Require((await a.ReceiveAsync(1024, _ct)).Read<PeerHello>(MessageKind.Negotiate).Index == target);
        Require((await b.ReceiveAsync(1024, _ct)).Read<PeerHello>(MessageKind.Negotiate).Index == 0);
    }

    private static WorkerResult[] Results(Group group, Exchange[] paths)
    {
        var duration = TimeSpan.FromMilliseconds(220).Ticks;
        var reports = new WorkerResult[group.Leases.Length];
        reports[0] = new WorkerResult(0, 0, duration,
            group.Job.TensorParallel ? 5 : paths.Length > 0 && group.Job.Workload.ReturnToEmbedding ? 3 : 2,
            paths.Sum(p => p.Sent), paths.Sum(p => p.Received), 1, "synthetic", null, null, null, 0,
            paths.Count(p => p.Route == Route.Direct), paths.Select(_ => new LinkSample(3, null, 2)).ToArray(),
            new GenerationUsage(1, [1], ["length"], [1], [null]));
        for (int i = 0; i < paths.Length; i++)
        {
            var path = paths[i];
            var direct = path.Route == Route.Direct;
            var rank = group.Job.Layers[i + 1].Slice;
            int calls = rank == null ? 2 : (rank.Heads > 0 ? 3 : 2) + (rank.TokenCount > 0 ? 1 : 0);
            reports[i + 1] = new WorkerResult(i + 1, 0, duration, calls, path.Received,
                path.Sent + (direct ? 13 : 12), 1, null, null, null, null, 0, direct ? 1 : 0);
        }
        return reports;
    }

    private async Task TransportAsync()
    {
        Route[][] scenarios = [[], [Route.Relay], [Route.Direct], [Route.Relay, Route.Direct, Route.Fallback]];
        Guid slow = Guid.Empty;
        foreach (var paths in scenarios)
        {
            var group = await SeedAsync(paths.Length + 1, tied: paths.Length != 1);
            await using var app = await HostAsync(Limits(relay: paths.All(p => p == Route.Direct) ? 0 : 4));
            await using var session = await TicketsAsync(app, group);
            database.Sql.Reset();
            await StartAsync(session, group, race: true);
            var opens = database.Sql.Statements;
            Require(opens.Length == group.Leases.Length + 1 &&
                opens.All(q => !q.Contains("[Params]") && !q.Contains("[ExecutionSpecJson]")));
            await ThrowsAsync<UnauthorizedAccessException>(() =>
                JoinAsync(app.Services.GetRequiredService<ExecutionBroker>(), group.Leases[0]));
            Require(await session.TryConnectAsync(0, 0, _ct) == null);
            Require(await session.TryConnectAsync(0, group.Leases.Length, _ct) == null);
            if (paths.Length > 1) Require(await session.TryConnectAsync(1, 2, _ct) == null);
            database.Sql.Reset();
            var elapsed = Task.Delay(250, _ct);
            var links = await Task.WhenAll(paths.Select((route, i) => ExchangeAsync(session, i + 1, route, race: i == 0)));
            Require(database.Sql.Statements.Length == 0);
            var reports = Results(group, links);
            // Same two-stage model and token counts. A faster worker can keep a larger share
            // without charging the requester more for network latency or elapsed time.
            if (paths is [Route.Relay]) slow = group.Job.TaskId;
            if (paths is [Route.Direct])
            {
                _speedComparison = (slow, group.Job.TaskId);
                reports = reports.Select(r => r with { DurationTicks = TimeSpan.FromMilliseconds(20).Ticks }).ToArray();
            }
            await CompleteAsync(session, group, reports, elapsed);
            await app.StopAsync(_ct);
            Console.WriteLine($"PASS {group.Leases.Length} controls incl Begin = {opens.Length} SQL, {paths.Length} links = 0 SQL, races, bytes, settlement.");
        }
    }

    private async Task CompleteAsync(Session session, Group group, WorkerResult[] reports, Task elapsed, bool sentProgress = false)
    {
        if (!sentProgress)
            await session.Controls[0].SendJsonAsync(MessageKind.Progress, new ClusterProgress("inference", 1, 1, 0), _ct);
        await elapsed;
        for (int i = 0; i < reports.Length; i++)
        {
            if (i == reports.Length - 1)
                Require(await StateAsync(group) is { Completed: 0, Earnings: 0, Charges: 0 } state && state.Open == reports.Length);
            await session.Controls[i].SendJsonAsync(MessageKind.Completed, reports[i], _ct);
        }
        foreach (var channel in session.Controls) (await channel.ReceiveAsync(0, _ct)).Ensure(MessageKind.Accepted);
        var result = await StateAsync(group);
        Require(result == new State(TaskState.Completed, reports.Length, 0, 0, reports.Length, reports.Length));
        _paidGroups.Enqueue(new PaidGroup(group, reports));
        Require(await session.TryConnectAsync(0, null, _ct) == null);
    }
}
