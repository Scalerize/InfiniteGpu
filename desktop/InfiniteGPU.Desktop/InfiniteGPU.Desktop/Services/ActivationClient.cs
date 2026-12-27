using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Contracts;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Peer;
using Microsoft.AspNetCore.SignalR;

namespace InfiniteGPU.Desktop.Services;

internal sealed record ActivationFile(string Path, long Bytes, string Sha256);

/// <summary>Runs in the desktop host. The offline AppContainer sees only verified local files.</summary>
internal sealed class ActivationClient(ITaskHub hub, Uri api, Func<bool> enabled, string[] stun,
    TimeSpan transferTimeout, TimeSpan retry)
{
    internal static FileStream Open(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unexpected output link.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            131072, FileOptions.Asynchronous | FileOptions.SequentialScan);
    }

    // True means that every window was committed by a receiver. The producer must
    // submit the original report only when at least one blob was required.
    internal async Task<bool> SendAsync(SubmitResultDto report, ActivationFile[] files,
        Func<int, CancellationToken, Task> upload, CancellationToken ct)
    {
        ActivationLinkDto[] links = [];
        if (enabled())
        {
            try { links = await hub.OfferActivations(report).WaitAsync(ct); }
            catch (HubException) when (!ct.IsCancellationRequested)
            {
                // Older API deployments have no activation rendezvous.
            }
        }

        if (links.Length == 0)
        {
            await UploadAsync(Enumerable.Range(0, files.Length).ToArray());
            return false;
        }
        if (links.Length > files.Length || links.Any(l => l.SourceId != report.SubtaskId ||
                l.ReceiverId == Guid.Empty || l.Receipt == null || (uint)l.OutputIndex >= (uint)files.Length) ||
            links.Select(l => l.OutputIndex).Distinct().Count() != links.Length)
            throw new InvalidDataException("Unexpected activation routes.");

        await Task.WhenAll(links.Select(l => SendOneAsync(l, files[l.OutputIndex], ct)));

        // A final channel close can overtake the last ACK. The server arbitrates that
        // race before any upload URL is requested and excludes already accepted files.
        var missing = await hub.ClaimActivationUploads(report.SubtaskId, report.LeaseId!.Value).WaitAsync(ct);
        if (missing.Any(i => (uint)i >= (uint)files.Length) || missing.Distinct().Count() != missing.Length)
            throw new InvalidDataException("Unexpected activation fallback.");
        await UploadAsync(missing);
        return missing.Length == 0;

        Task UploadAsync(int[] parts) => Parallel.ForEachAsync(parts,
            new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 3 },
            async (index, token) => await upload(index, token));
    }

    private async Task SendOneAsync(ActivationLinkDto link, ActivationFile file, CancellationToken ct)
    {
        try
        {
            await using var channel = await ConnectAsync(link, true, ct);
            if (!ActivationTransfer.IsDirect(channel) || !enabled()) return;
            await using var input = Open(file.Path);
            await ActivationTransfer.SendAsync(channel, input, file.Bytes, file.Sha256, ct, link.Receipt);
        }
        catch (Exception ex) when (MayFallBack(ex, ct)) { /* The broker decides whether a PUT remains necessary. */ }
    }

    internal async Task<bool[]> ReceiveInputsAsync(ExecutionRequestedDto work, PipelineActivation[] inputs,
        Func<int, string> path, CancellationToken ct)
    {
        var received = new bool[inputs.Length];
        if (work.ActivationLinks is not { Length: > 0 } links) return received;
        if (links.Length > inputs.Length || links.Select(l => l.InputIndex).Distinct().Count() != links.Length)
            throw new InvalidDataException("Duplicate activation pairing.");
        foreach (var link in links)
        {
            if ((uint)link.InputIndex >= (uint)inputs.Length || link.ReceiverId != work.Subtask.Id || link.Receipt != null ||
                !ArtifactReference.TryParse(inputs[link.InputIndex].FileUrl, out var file) ||
                file.SubtaskId != link.SourceId || file.TaskId != work.Subtask.TaskId ||
                file.FileType != TaskUploadFileType.Output || file.FileExtension != "igpa")
                throw new InvalidDataException("Unexpected activation pairing.");
        }

        // Every handshake must start now. Never block another input's acknowledgement by
        // waiting for an upload while one of its peers is still waiting to negotiate.
        await Task.WhenAll(links.Select(async link =>
        {
            var i = link.InputIndex;
            received[i] = await ReceiveAsync(link, work.LeaseId, inputs[i], path(i), ct);
        }));
        if (links.Any(l => !received[l.InputIndex]))
            await WaitForCommitAsync(work.Subtask.Id, work.LeaseId, ct);
        return received;
    }

    internal async Task<bool> ReceiveAsync(ActivationLinkDto link, Guid lease, PipelineActivation part,
        string path, CancellationToken ct)
    {
        try
        {
            await using var channel = await ConnectAsync(link, false, ct);
            if (!ActivationTransfer.IsDirect(channel) || !enabled()) return false;
            await ActivationTransfer.ReceiveAsync(channel, path, part.Bytes, part.Sha256, ct,
                (receipt, token) => hub.ConfirmActivation(new(link.ReceiverId, lease, link.SourceId,
                    link.OutputIndex, part.Bytes, part.Sha256, receipt)).WaitAsync(token),
                TimeSpan.FromSeconds(link.NegotiationSeconds));
            return true;
        }
        catch (Exception ex) when (MayFallBack(ex, ct)) { return false; }
    }

    internal async Task WaitForCommitAsync(Guid receiver, Guid lease, CancellationToken ct)
    {
        var delay = TimeSpan.FromMilliseconds(100);
        while (!await hub.ActivationReady(receiver, lease).WaitAsync(ct))
        {
            await Task.Delay(delay, ct);
            delay = TimeSpan.FromMilliseconds(Math.Min(retry.TotalMilliseconds, 2 * delay.TotalMilliseconds));
        }
    }

    internal async Task<IMessageChannel> ConnectAsync(ActivationLinkDto link, bool sender, CancellationToken ct,
        TimeSpan? peerTimeout = null)
    {
        if (link.NegotiationSeconds is < 1 or > 45)
            throw new InvalidDataException("Invalid WebRTC timeout.");
        var timeout = TimeSpan.FromSeconds(link.NegotiationSeconds);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lifetime.CancelAfter(4 * timeout);
        var socket = await PeerSocket.ConnectAsync(api, ClusterProtocol.ActivationLink, link.Ticket,
            ActivationTransfer.FrameBytes, timeout, 4 * timeout, lifetime.Token);
        try
        {
            // Even a peer that opted out after reservation sends its refusal to the broker.
            // NegotiateAsync exchanges no ICE candidates unless both peers still agree.
            return await DirectNegotiation.NegotiateAsync(socket, link.ReceiverId, sender ? 0 : 1, 1, enabled(),
                stun, timeout, peerTimeout ?? transferTimeout, ActivationTransfer.FrameBytes, lifetime.Token);
        }
        catch
        {
            await socket.DisposeAsync();
            throw;
        }
    }

    private static bool MayFallBack(Exception ex, CancellationToken ct) =>
        !ct.IsCancellationRequested && ex is not OutOfMemoryException;
}
