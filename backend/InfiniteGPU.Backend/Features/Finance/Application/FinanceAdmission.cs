using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Finance.Application;

/// <summary>One fixed window per authenticated account, independent of the proxy and shared NAT.</summary>
internal sealed class FinanceAdmission(IOptions<FinanceOptions> limits, TimeProvider time)
{
    internal const string Requests = "finance";
    internal const string Webhooks = "stripe-notifications";

    private readonly Dictionary<string, int> _writes = new(StringComparer.Ordinal);
    private readonly Queue<(string Owner, long Until)> _expiry = new();
    private readonly Lock _gate = new();

    internal bool Admit(string owner)
    {
        lock (_gate)
        {
            long now = time.GetTimestamp();
            while (_expiry.TryPeek(out var entry) && entry.Until <= now) _writes.Remove(_expiry.Dequeue().Owner);
            if (_writes.TryGetValue(owner, out var count))
            {
                if (count >= limits.Value.WritesPerMinute) return false;
                _writes[owner] = count + 1;
            }
            else
            {
                if (_writes.Count >= limits.Value.TrackedAccounts) return false;
                _writes.Add(owner, 1);
                _expiry.Enqueue((owner, now + 60 * time.TimestampFrequency));
            }
            return true;
        }
    }
}
