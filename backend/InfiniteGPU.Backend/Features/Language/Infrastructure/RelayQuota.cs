using InfiniteGPU.Backend.Features.Language.Domain;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Language.Infrastructure;

/// <summary>A bounded fallback for NATs where a direct connection is unavailable. Shared by the single B1 process.</summary>
public sealed class RelayQuota(IOptions<LanguageOptions> options, TimeProvider time)
{
    private readonly object _gate = new();
    private readonly long _limit = options.Value.MaxHourlyRelayMiB * 1048576L;
    private readonly long[] _minutes = new long[60];
    private long _minute;
    private long _bytes;

    internal void Charge(int bytes)
    {
        lock (_gate)
        {
            long now = time.GetUtcNow().ToUnixTimeSeconds() / 60;
            for (long i = Math.Max(now - 59, _minute + 1); i <= now; i++)
            {
                _bytes -= _minutes[i % 60];
                _minutes[i % 60] = 0;
            }
            _minute = Math.Max(_minute, now);
            if (bytes < 0 || _bytes + bytes > _limit) throw new IOException("Relay budget exhausted.");
            _bytes += bytes;
            _minutes[_minute % 60] += bytes;
        }
    }
}
