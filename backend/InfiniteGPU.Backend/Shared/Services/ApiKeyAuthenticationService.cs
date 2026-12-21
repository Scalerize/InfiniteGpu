using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;

namespace InfiniteGPU.Backend.Shared.Services;

public sealed class ApiKeyAuthenticationService(AppDbContext db, TimeProvider time)
{
    public const string ApiKeyHeaderName = "X-Api-Key";

    private static bool Exact(string first, string second)
    {
        Span<byte> expected = stackalloc byte[512];
        Span<byte> actual = stackalloc byte[512];
        try
        {
            int a = Encoding.UTF8.GetBytes(first, expected);
            int b = Encoding.UTF8.GetBytes(second, actual);
            return CryptographicOperations.FixedTimeEquals(expected[..a], actual[..b]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expected);
            CryptographicOperations.ZeroMemory(actual);
        }
    }

    public async Task<string?> AuthenticateAsync(IHeaderDictionary headers, CancellationToken ct)
    {
        if (!headers.TryGetValue(ApiKeyHeaderName, out var values) || values.Count != 1 ||
            values[0]?.Trim() is not { Length: > 0 and <= 128 } value || value.Any(char.IsControl)) return null;
        var key = await ApiKeyStore.Active(db, value, ct);
        if (key == null || !Exact(key.Value, value)) return null;
        var now = time.GetUtcNow().UtcDateTime;
        await ApiKeyStore.TouchAsync(db, key, now, now.AddMinutes(-5), ct);
        return key.Owner;
    }

    public Task<string?> GetLatestAsync(string owner, CancellationToken ct) => ApiKeyStore.Latest(db, owner, ct);
}
