using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Compute.Transport;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

/// <summary>Short-lived hints for this exact route. No peer addresses, payloads, price or eligibility changes.</summary>
public sealed class RecentRoutes(IOptions<LanguageOptions> options) : IDisposable
{
    private sealed record Observation(LinkSample? Sample, bool Direct);

    private readonly MemoryCache _entries = new(new MemoryCacheOptions { SizeLimit = options.Value.RouteCacheEntries });
    private readonly TimeSpan _age = TimeSpan.FromMinutes(options.Value.RouteAgeMinutes);
    internal bool Any => _entries.Count > 0;
    private Observation? Lookup(string first, string second) =>
        _entries.TryGetValue((first, second), out Observation? value) ? value : null;
    internal LinkSample? Find(string first, string second) => Lookup(first, second)?.Sample;
    internal bool Direct(string first, string second) => Lookup(first, second)?.Direct == true;

    internal void Observe(ReservedMember[] members, ReadOnlySpan<bool> direct)
    {
        string first = members[0].Lease.DeviceId.ToString("N");
        for (int i = 0; i < direct.Length; ++i)
            Observe(first, members[i + 1].Lease.DeviceId.ToString("N"), direct[i]);
    }

    // Only the server-observed handshake determines whether this pair used the relay.
    // A changed route invalidates previous bandwidth and latency measurements.
    internal void Observe(string first, string second, bool direct)
    {
        var previous = Lookup(first, second);
        Save(first, second, previous?.Direct == direct ? previous : new(null, direct));
    }

    internal void Remember(ReservedMember[] members, LinkSample[]? paths)
    {
        if (paths == null || paths.Length + 1 != members.Length) return;
        string first = members[0].Lease.DeviceId.ToString("N");
        for (int i = 0; i < paths.Length; i++)
            Record(first, members[i + 1].Lease.DeviceId.ToString("N"), paths[i]);
    }

    internal void Record(string first, string second, LinkSample sample)
    {
        if (first == second || sample.Exchanges is < 1 or > 100_000_000 ||
            sample.RoundTripMs is { } latency && (!double.IsFinite(latency) || latency is < 0.1 or > 10000) ||
            sample.MegabitsPerSecond is { } bandwidth && (!double.IsFinite(bandwidth) || bandwidth is < 0.01 or > 100000) ||
            sample is { RoundTripMs: null, MegabitsPerSecond: null }) return;
        var previous = Lookup(first, second);
        var last = previous?.Sample;
        static double? Smooth(double? now, double? previous) =>
            now.HasValue && previous.HasValue ? 0.6 * now + 0.4 * previous : now ?? previous;
        var blended = new LinkSample(Smooth(sample.RoundTripMs, last?.RoundTripMs),
            Smooth(sample.MegabitsPerSecond, last?.MegabitsPerSecond), sample.Exchanges);
        Save(first, second, new(blended, previous?.Direct == true));
    }

    private void Save(string first, string second, Observation value)
    {
        var settings = new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(_age);
        _entries.Set((first, second), value, settings);
        _entries.Set((second, first), value, settings);
    }

    public void Dispose() => _entries.Dispose();
}
