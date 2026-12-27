using System.Threading.Channels;
using InfiniteGPU.Backend.Features.Dispatch.Web;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Desktop.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR.Client;
using TypedSignalR.Client;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    // The same server and desktop session can replay exact protocol records
    // or drive an actual pair of Windows AppContainers on a synthetic fixture.
    private interface IGuidanceWorkload
    {
        PipelineParameters Program { get; }
        Task<SubmitResultDto> RunAsync(ExecutionRequestedDto dto, PipelineParameters job, int device,
            GuidanceSession? session, CancellationToken ct);
    }

    // SQL reservations and typed hub calls connect two independent desktop
    // sessions through real WebRTC. Scripted local pipes make every byte of
    // both roles deterministic, including a tensor spanning several packets.
    private async Task GuidanceHandoffAsync(IGuidanceWorkload? execution = null)
    {
        await using var db = database.Open();
        var verifier = new Verifier { Available = true };
        await using var app = await LoopbackHost.StartAsync(database.DbOptions, database.Settings, _ct,
            services => services.AddSingleton<TimeProvider>(database.Clock), host =>
            {
                host.UseWebSockets();
                host.MapGet(ClusterProtocol.ActivationLink, ActivationEndpoint.ConnectAsync);
            }, artifacts: verifier);
        await using var a = CreateClient(app.BaseAddress, Requester, "guidance-a");
        await using var b = CreateClient(app.BaseAddress, Requester, "guidance-b");
        var grants = Channel.CreateUnbounded<(HubConnection Client, ExecutionRequestedDto Work)>();
        foreach (var client in new[] { a, b })
        {
            client.On<ExecutionRequestedDto>("OnExecutionRequested", work => { grants.Writer.TryWrite((client, work)); });
            await client.StartAsync(_ct);
            await client.InvokeAsync("JoinAvailableTasks", Requester, "Provider",
                GuidanceHardware() with { PersonalOnly = true, AvailableRamBytes = client == a ? 16 * GiB : 3 * GiB }, _ct);
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        limit.CancelAfter(TimeSpan.FromSeconds(execution == null ? 90 : 240));
        var ct = limit.Token;
        var profile = execution == null ? PairProfile with { Required = true } :
            Present(execution.Program.Partition?.Stages[1].Guidance);
        var job = await ActivationPlanAsync(db, 3, personal: true, guidance: profile, model: execution?.Program);
        await a.InvokeAsync("BroadcastAvailableTasks", ct);
        var (source, initial) = await grants.Reader.ReadAsync(ct);
        Require(initial.Subtask.Id == job.Id && initial.ActivationLinks == null && initial.GuidanceLink == null);
        var context = execution == null ? ActivationReport(job.TaskId, job.Id, initial.LeaseId, [GuidedOutput]) :
            await execution.RunAsync(initial, ReadGuided(initial.Subtask.ParametersJson), source == a ? 0 : 1, null, ct);
        Elapse(context.Metrics);
        await source.CreateHubProxy<ITaskHub>(ct).SubmitResult(context);
        await a.InvokeAsync("BroadcastAvailableTasks", ct);
        var (leader, first) = await grants.Reader.ReadAsync(ct);
        Require(first.GuidanceLink == null && first.ActivationLinks == null);
        var positiveHub = leader.CreateHubProxy<ITaskHub>(ct);
        var pending = Open(positiveHub, first);
        var confirmation = grants.Reader.ReadAsync(ct).AsTask();
        if (await Task.WhenAny(pending, confirmation) == pending)
        {
            await pending;
            throw new InvalidDataException("A direct pair was not reserved.");
        }
        var (peer, second) = await confirmation;
        Require(peer != leader && second.GuidanceLink is { Receipt: null } link &&
            link.SourceId == first.Subtask.Id && link.ReceiverId == second.Subtask.Id &&
            !second.Subtask.ParametersJson.Contains(link.Ticket) && second.ActivationLinks == null);
        var negativeHub = peer.CreateHubProxy<ITaskHub>(ct);
        Func<TimeSpan, CancellationToken, ValueTask>? stopRenewing = null;
#if DISPATCH_REAL_PIPELINES
        using var remote = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var renewals = new ExecutionHeartbeat(negativeHub, second.Subtask.Id,
            second.LeaseId, remote, TimeSpan.FromSeconds(2));
        stopRenewing = renewals.StopRenewingAsync;
#endif
        var partner = await Open(negativeHub, second);
        await using var helper = Present(partner.Session);
        var owner = await pending;
        await using var sender = Present(owner.Session);
        var seat = Present(owner.Job.GuidanceSeat);
        Require(!seat.Negative && partner.Job.GuidanceSeat == (seat with { Negative = true }));
        SubmitResultDto result;
        ExecutionMetricsDto helperMetrics;
        if (execution == null)
        {
            var wire = new GuidanceWire(profile, seat.Scope, 1 << 20);
            using var aOutput = await GuidanceFramesAsync(wire, profile, false, ct);
            using var bOutput = await GuidanceFramesAsync(wire, profile, true, ct);
            using var aInput = new MemoryStream();
            using var bInput = new MemoryStream();
            await Task.WhenAll(sender.BridgeAsync(aOutput, aInput, ct), helper.BridgeAsync(bOutput, bInput, ct));
            Require(aInput.ToArray().SequenceEqual(bOutput.ToArray()) && bInput.ToArray().SequenceEqual(aOutput.ToArray()));
            result = ActivationReport(job.TaskId, first.Subtask.Id, first.LeaseId, [GuidedOutput]);
            helperMetrics = result.Metrics;
        }
        else
        {
            using var pair = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var results = await Task.WhenAll(Run(first, owner.Job, leader, sender), Run(second, partner.Job, peer, helper));
            result = results[0];
            helperMetrics = results[1].Metrics;
            Require(results[1].Outputs == null);

            async Task<SubmitResultDto> Run(ExecutionRequestedDto request, PipelineParameters parameters,
                HubConnection host, GuidanceSession route)
            {
                try { return await execution.RunAsync(request, parameters, host == a ? 0 : 1, route, pair.Token); }
                catch { await pair.CancelAsync(); throw; }
            }
        }
        Elapse(result.Metrics, helperMetrics);
        await Task.WhenAll(sender.SealAsync(ct),
            helper.ConfirmAsync(negativeHub, second.LeaseId, helperMetrics, ct, stopRenewing));
        Require((await TestQueries.State(db, second.Subtask.Id, ct)) is
            { LiveLeases: 0, Status: SubtaskStatus.Executing, Debits: 0, Earnings: 0 });
        await positiveHub.SubmitResult(result);
        await a.InvokeAsync("BroadcastAvailableTasks", ct);
        var (terminal, last) = await grants.Reader.ReadAsync(ct);
        Require(last.GuidanceLink == null && ReadGuided(last.Subtask.ParametersJson).GuidanceSeat == null);
        var final = execution == null ? LastReport(last.Subtask.Id, last.LeaseId) :
            await execution.RunAsync(last, ReadGuided(last.Subtask.ParametersJson), terminal == a ? 0 : 1, null, ct);
        Elapse(final.Metrics);
        await terminal.CreateHubProxy<ITaskHub>(ct).SubmitResult(final);
        Require((await TestQueries.State(db, second.Subtask.Id, ct)) is
            { LiveLeases: 0, Status: SubtaskStatus.Completed, Parent: TaskState.Completed, Debits: 0, Earnings: 0 });
        Require(!grants.Reader.TryRead(out _) && verifier.Files.Count == (execution == null ? 2 : 3));
        Console.WriteLine($"PASS SQL + SignalR + WebRTC guidance, {profile.PayloadBytes} tensor bytes, private 16/3 GiB offers.");

        void Elapse(params ExecutionMetricsDto[] metrics)
        {
            int seconds = checked((int)Math.Ceiling(metrics.Max(m => m.DurationSeconds)) + 1);
            Require(seconds < _limits.LeaseSeconds);
            Advance(Math.Max(3, seconds));
        }

        Task<(PipelineParameters Job, GuidanceSession? Session)> Open(ITaskHub hub, ExecutionRequestedDto dto)
        {
            var client = new ActivationClient(hub, app.BaseAddress, () => true, [], TimeSpan.FromSeconds(12),
                TimeSpan.FromSeconds(1));
            return GuidanceSession.OpenAsync(client, hub, dto, ReadGuided(dto.Subtask.ParametersJson),
                () => true, TimeSpan.FromSeconds(execution == null ? 24 : 90), ct);
        }
    }

    private static async Task<MemoryStream> GuidanceFramesAsync(GuidanceWire wire, PipelineGuidance profile,
        bool negative, CancellationToken ct)
    {
        var frames = new MemoryStream();
        await using var pipe = new GuidancePipe(Stream.Null, frames);
        await Frame(MessageKind.Ready, profile.First, negative ? 1 : 0);
        if (!negative) await Frame(MessageKind.Begin, profile.First, 0);
        for (int step = profile.First; step < profile.End; ++step)
            await Frame(negative ? MessageKind.Result : MessageKind.Execute, step, 700 - step);
        await Frame(negative ? MessageKind.Completed : MessageKind.Finish, profile.End, 0);
        frames.Position = 0;
        return frames;

        async Task Frame(MessageKind kind, int index, int clock)
        {
            await pipe.SendAsync(kind, wire.Header(kind, index, clock), ct);
            int bytes = wire.BodyBytes(kind);
            for (int offset = 0; offset < bytes; offset += GuidanceWire.FrameBytes)
            {
                var chunk = new byte[Math.Min(bytes - offset, GuidanceWire.FrameBytes)];
                Array.Fill(chunk, (byte)((int)kind + index + offset / GuidanceWire.FrameBytes));
                await pipe.SendAsync(MessageKind.Block, chunk, ct);
            }
        }
    }
}
