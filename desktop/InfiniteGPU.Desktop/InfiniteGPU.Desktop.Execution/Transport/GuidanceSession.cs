using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Peer;

namespace InfiniteGPU.Desktop.Services;

/// <summary>A private, direct prediction channel. The worker sees only typed,
/// size-bounded frames. The lease, ticket and receipt remain in the host.</summary>
internal sealed class GuidanceSession : IAsyncDisposable
{
    private readonly IMessageChannel _channel;
    private readonly GuidanceSeat _seat;
    private readonly GuidanceWire _wire;
    private readonly ActivationLinkDto _link;
    private readonly Func<bool> _enabled;

    private GuidanceSession(IMessageChannel channel, GuidanceSeat seat, GuidanceWire wire,
        ActivationLinkDto link, Func<bool> enabled)
    {
        _channel = channel;
        _seat = seat;
        _wire = wire;
        _link = link;
        _enabled = enabled;
    }

    internal static async Task<(PipelineParameters Job, GuidanceSession? Session)> OpenAsync(
        ActivationClient direct, ITaskHub hub, ExecutionRequestedDto work, PipelineParameters job,
        Func<bool> enabled, TimeSpan timeout, CancellationToken ct)
    {
        if (job.Partition is not { } partition || (uint)partition.Index >= (uint)partition.Stages.Length ||
            partition.Stages[partition.Index].Guidance is not { } profile)
        {
            if (job.GuidanceSeat != null || work.GuidanceLink != null)
                throw new InvalidDataException("Unexpected guidance route.");
            return (job, null);
        }

        partition.ValidateStages();
        if (work.ActivationLinks != null || job.Pipeline.Runtime != PipelineBundle.ComponentRuntime ||
            job.Pipeline.Limits is not { } limits || profile.Steps != limits.DiffusionSteps ||
            job.Passage != null || job.Assembly != null || work.LeaseId == Guid.Empty)
            throw new InvalidDataException("Incompatible guidance assignment.");
        long maximum = (long)limits.MaxActivationMiB << 20;
        _ = GuidanceWire.Validate(profile, maximum);
        var id = work.Subtask.Id;
        GuidanceSeat seat;
        ActivationLinkDto route;
        if (job.GuidanceSeat is { Negative: true } negative)
        {
            if (job.Inputs.Count != 0 || job.Pipeline.Inputs.Length != 0 || limits.DiffusionSeed != null ||
                partition.Input != null || work.GuidanceLink is not { Receipt: null } receiver || receiver.ReceiverId != id)
                throw new InvalidDataException("Unexpected negative guidance assignment.");
            seat = negative;
            route = receiver;
        }
        else
        {
            if (partition.Input == null || work.GuidanceLink != null || job.GuidanceSeat != null)
                throw new InvalidDataException("Unexpected positive guidance assignment.");
            var result = await hub.ReserveGuidance(id, work.LeaseId, enabled()).WaitAsync(ct);
            if (!profile.Required && result is { Link: null, Scope: null, Diagnostic: "guidance_unavailable" })
                return (job.SerialGuidance(), null);
            if (result is not { Link: { Receipt: { } proof } sender, Scope: { } scope, Diagnostic: null } ||
                sender.SourceId != id || GuidanceSeat.Session(proof) != scope)
                throw new InvalidDataException("Paired guidance requires a second available PC and a direct connection.");
            seat = new(scope, false);
            route = sender;
            job = job with { GuidanceSeat = seat };
        }

        if (route.SourceId == Guid.Empty || route.ReceiverId == Guid.Empty || route.ReceiverId == route.SourceId ||
            route.OutputIndex != 0 || route.InputIndex != 0 || string.IsNullOrWhiteSpace(route.Ticket))
            throw new InvalidDataException("Invalid direct guidance route.");
        var wire = new GuidanceWire(profile, seat.Scope, maximum);
        IMessageChannel channel;
        try { channel = await direct.ConnectAsync(route, !seat.Negative, ct, timeout); }
        catch (Exception error) when (!ct.IsCancellationRequested && error is not OutOfMemoryException)
        {
            throw new InvalidDataException("A direct connection could not be established for paired guidance.");
        }
        if (!ActivationTransfer.IsDirect(channel) || !enabled())
        {
            await channel.DisposeAsync();
            throw new InvalidDataException("A direct connection is required to share a guidance prediction.");
        }
        return (job, new GuidanceSession(channel, seat, wire, route, enabled));
    }

    internal static void VerifyStage(PipelineBundle bundle, PipelineStage stage, string task,
        PipelineRuntimeLimits limits)
    {
        if (stage.Guidance is not { } profile) return;
        var size = new RenderExtent(limits.DiffusionVideoWidth, limits.DiffusionVideoHeight,
            limits.DiffusionVideoFrames, limits.DiffusionTextLength, task == "image-to-video");
        if (task is not ("image-to-video" or "text-to-video") ||
            bundle.Layout?.Diffusion?.PairedGuidance(size, stage.First, limits.DiffusionSteps,
                limits.DiffusionGuidance, new PipelineRuntimeLimits().DiffusionGuidance) !=
                (profile with { Required = false }) ||
            stage.MemoryBytes < GuidanceWire.Workspace(profile))
            throw new InvalidDataException("Guidance profile differs from the pinned model and assignment.");
    }

    internal Task BridgeAsync(Stream output, Stream input, CancellationToken ct) =>
        _wire.BridgeAsync(_seat.Negative, new GuidancePipe(output, input), _channel, ct, _enabled);

    internal Task SealAsync(CancellationToken ct)
    {
        if (_seat.Negative || !_enabled() || _link.Receipt is not { } proof)
            throw new InvalidDataException("The guidance connection is no longer available.");
        return _wire.SealAsync(_channel, proof, ct);
    }

    internal Task ConfirmAsync(ITaskHub hub, Guid leaseId, ExecutionMetricsDto metrics, CancellationToken ct,
        Func<TimeSpan, CancellationToken, ValueTask>? beforeReceipt = null, TimeSpan? renewalWindow = null)
    {
        if (!_seat.Negative || !_enabled())
            throw new InvalidDataException("The guidance connection is no longer available.");
        return _wire.ConfirmAsync(_channel, async (proof, token) =>
        {
            // Keep renewing throughout staging, prediction and the wait for the
            // other host. Only after a valid direct receipt, replace the timer
            // with one explicit renewal. A stalled confirmation cannot outlive
            // a normal heartbeat window, and every server write checks expiry.
            var timeout = renewalWindow ?? TimeSpan.FromSeconds(10);
            if (beforeReceipt != null) await beforeReceipt(timeout, token);
            token.ThrowIfCancellationRequested();
            await hub.ReportLeaseProgress(_link.ReceiverId, leaseId, 99).WaitAsync(timeout, token);
            return _enabled() && await hub.ConfirmGuidance(
                new(_link.ReceiverId, leaseId, _link.SourceId, proof, metrics)).WaitAsync(timeout, token);
        }, ct);
    }

    public ValueTask DisposeAsync() => _channel.DisposeAsync();
}
