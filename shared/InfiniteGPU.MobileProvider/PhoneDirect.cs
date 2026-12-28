using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Transport;
using InfiniteGPU.Peer;
using Microsoft.AspNetCore.SignalR.Client;

namespace InfiniteGPU.MobileProvider;

// This sample stays on the device. Changing permission or losing the selected
// public address invalidates an in-flight channel without cancelling the job.
internal readonly record struct PhoneDirectPath
{
    private PhoneDirectPath(bool local, IPAddress? address) => (Local, PublicAddress) = (local, address);

    internal static PhoneDirectPath WithLocalAccess => new(true, null);
    internal static PhoneDirectPath PublicOnly(IPAddress? address) =>
        address != null && RegionAnswer.IsPublicIPv6(address) ? new(false, address) : default;

    private bool Local { get; }
    internal IPAddress? PublicAddress { get; }
    internal bool Available => Local || PublicAddress != null;
    internal bool Permits(PhoneResources sample) =>
        Available && sample.SharingAllowed && sample.Suspension == null && this == sample.DirectPath;
}

/// <summary>One outbound channel per granted region. The caller has already stored the canonical output.</summary>
public sealed class PhoneDirect : IDisposable
{
    public static bool Available => OperatingSystem.IsAndroid() &&
        RuntimeInformation.ProcessArchitecture == Architecture.Arm64 &&
        (Socket.OSSupportsIPv4 || Socket.OSSupportsIPv6) && RegionAnswer.Available;

    private readonly HubConnection _hub;
    private readonly RegionLease _lease;
    private readonly Func<bool> _enabled;
    private readonly IPAddress? _publicAddress;
    private RegionAnswer? _sender;
    private CancellationTokenSource? _deadline;
    private DirectWindow? _window;
    private bool _closed;

    internal PhoneDirect(HubConnection hub, RegionLease lease, Func<bool> enabled, IPAddress? publicAddress = null)
    {
        _hub = hub;
        _lease = lease;
        _enabled = enabled;
        _publicAddress = publicAddress;
    }

    internal async Task SendAsync(RegionLease lease, byte[] output, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_closed || !ReferenceEquals(_lease, lease) || !RegionAnswer.Available) return;
        try
        {
            // A single deadline covers all files, including ICE establishment and credit waits.
            var duration = TimeSpan.FromSeconds(6);
            _deadline ??= new CancellationTokenSource(duration);
            _window ??= new DirectWindow(_enabled, _deadline.Token, duration, lease.Subtask.ExecutionSpec.RegionReuse.ExpiresAtUtc);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _deadline.Token);
            var token = timeout.Token;
            if (!_window.IsOpen()) { Dispose(); return; }
            if (_sender == null)
            {
                var task = lease.Subtask.TaskId;
                var offer = await _hub.InvokeAsync<string?>(DirectPacket.Claim, task, lease.LeaseId, token)
                    .ConfigureAwait(false);
                if (offer == null || !_window.IsOpen()) { Dispose(); return; }
                _sender = _publicAddress == null ? new RegionAnswer() : new RegionAnswer(_publicAddress);
                var answer = await _sender.AnswerAsync(offer, token).ConfigureAwait(false);
                if (!_window.IsOpen() || !await _hub.InvokeAsync<bool>(DirectPacket.Answer, task, lease.LeaseId,
                    answer, token).ConfigureAwait(false)) { Dispose(); return; }
                await _sender.OpenAsync(token).ConfigureAwait(false);
            }
            if (!_window.IsOpen()) { Dispose(); return; }
            await _sender.SendAsync(output, token, _window.IsOpen).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            // A previous server, failed ICE route, revoked consent or interrupted peer leaves the durable copy intact.
            Dispose();
        }
    }

    internal async Task FinishAsync(CancellationToken ct)
    {
        if (_closed || _sender == null || _deadline == null) return;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, _deadline.Token);
        try
        {
            if (_window?.IsOpen() == true) await _sender.FinishAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _deadline?.Dispose();
        _sender?.Dispose();
    }
}
