using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

/// <summary>One bounded admission path for the public credential endpoints and reset email queue.</summary>
internal sealed class AuthAdmission(IOptions<AuthOptions> options, TimeProvider time)
{
    private sealed record Window(long Expires, int Attempts);
    private readonly AuthOptions _limits = options.Value;
    private readonly Dictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private readonly PriorityQueue<string, long> _expiration = new();
    private readonly Lock _gate = new();
    private int _inFlight;

    private readonly Channel<string> _resets = Channel.CreateBounded<string>(
        new BoundedChannelOptions(options.Value.ResetQueueCapacity)
        {
            SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait
        });

    public bool TryEnter(IPAddress? remote)
    {
        var key = remote?.MapToIPv6().ToString() ?? "unknown";
        lock (_gate)
        {
            if (_inFlight >= _limits.MaxConcurrentChecks) return false;
            var now = Expire();
            if (_windows.TryGetValue(key, out var current))
            {
                if (current.Attempts >= _limits.AttemptsPerMinute) return false;
                _windows[key] = current with { Attempts = current.Attempts + 1 };
            }
            else if (!Track(key, now + TimeSpan.TicksPerMinute)) return false;
            _inFlight++;
            return true;
        }
    }

    public void Exit()
    {
        lock (_gate) { _inFlight--; }
    }

    public bool TryQueue(string normalizedEmail)
    {
        // Keep the address only for the lifetime of the delivery, not for the whole cooldown.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalizedEmail)));
        lock (_gate)
        {
            var now = Expire();
            if (_windows.ContainsKey(key)) return true;
            if (_windows.Count >= _limits.MaxTrackedKeys || !_resets.Writer.TryWrite(normalizedEmail)) return false;
            return Track(key, now + TimeSpan.FromSeconds(_limits.ResetCooldownSeconds).Ticks);
        }
    }

    public IAsyncEnumerable<string> PendingAsync(CancellationToken ct) => _resets.Reader.ReadAllAsync(ct);

    private bool Track(string key, long expires)
    {
        if (_windows.Count >= _limits.MaxTrackedKeys) return false;
        _windows.Add(key, new Window(expires, 1));
        _expiration.Enqueue(key, expires);
        return true;
    }

    private long Expire()
    {
        var now = time.GetUtcNow().UtcTicks;
        while (_expiration.TryPeek(out var key, out var expires) && expires <= now)
        {
            _windows.Remove(key);
            _expiration.Dequeue();
        }
        return now;
    }
}
