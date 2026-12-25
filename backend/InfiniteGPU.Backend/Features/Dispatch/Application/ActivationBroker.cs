using System.Security.Cryptography;
using InfiniteGPU.Backend.Features.Dispatch.Domain;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Infrastructure;
using InfiniteGPU.Compute.Transport;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Dispatch.Application;

/// <summary>Short-lived signaling only. Every ticket is private to one worker and one direction.</summary>
public sealed partial class ActivationBroker(IOptions<DispatchOptions> options, RecentRoutes? routes = null) : IDisposable
{
    internal sealed record Seat(PeerLink Link, WorkerLease Source, WorkerLease Receiver, bool Producer)
    {
        internal WorkerLease Worker => Producer ? Source : Receiver;
    }

    private readonly MemoryCache _tickets = new(new MemoryCacheOptions());
    private readonly int _negotiation = options.Value.ActivationNegotiationSeconds;
    internal int LifetimeSeconds => 4 * _negotiation;

    internal (ActivationLinkDto Sender, ActivationLinkDto Receiver) Pair(WorkerLease source, ActivationAssignment assignment)
    {
        var receiver = assignment.Grant.ReceiverLease();
        var link = new PeerLink();
        ActivationLinkDto Issue(bool producer)
        {
            var ticket = RandomNumberGenerator.GetHexString(64);
            _tickets.Set(ticket, new Seat(link, source, receiver, producer), TimeSpan.FromSeconds(LifetimeSeconds));
            return new(source.SubtaskId, receiver.SubtaskId, assignment.OutputIndex, assignment.InputIndex,
                ticket, _negotiation, producer ? assignment.Receipt : null);
        }
        return (Issue(true), Issue(false));
    }

    internal Seat? Redeem(string? ticket)
    {
        if (ticket is not { Length: 64 } || !_tickets.TryGetValue(ticket, out Seat? seat) || seat == null ||
            !seat.Link.TryReserve(seat.Producer)) return null;
        _tickets.Remove(ticket);
        return Consenting(seat) ? seat : null;
    }

    private static bool Consenting(Seat seat) => LiveWorkers.AllowsActivations(seat.Source) &&
        LiveWorkers.AllowsActivations(seat.Receiver) && seat.Source.DeviceId != seat.Receiver.DeviceId;

    internal async Task ConnectAsync(Seat seat, IMessageChannel channel, CancellationToken ct)
    {
        if (!Consenting(seat)) return;
        await seat.Link.AttachDirectAsync(seat.Producer, channel, seat.Receiver.SubtaskId, LifetimeSeconds, ct);
        if (seat.Producer)
            routes?.Observe(seat.Source.DeviceId.ToString("N"), seat.Receiver.DeviceId.ToString("N"),
                await seat.Link.Negotiated);
    }

    public void Dispose() => _tickets.Dispose();
}
