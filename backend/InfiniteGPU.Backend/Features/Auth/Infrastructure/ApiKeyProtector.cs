using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Backend.Shared.Options;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

/// <summary>The master is supplied by the host. Only the fingerprint is persisted on newly issued keys.</summary>
public sealed class ApiKeyProtector(IOptions<ServiceKeyOptions> options, IOptions<JwtOptions> jwt)
{
    internal bool MigrationEnabled => options.Value.MigrateLegacyOnStartup;

    internal static string Generate()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        try { return "igpu_" + WebEncoders.Base64UrlEncode(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal string Fingerprint(string secret)
    {
        // Preserve the established v1 format for keys issued before ServiceKeys was configured.
        var master = options.Value.MasterSecret ?? jwt.Value.Key;
        if (!ServiceKeyOptions.ValidSecret(master)) throw new InvalidOperationException("The API key store is not configured.");
        ReadOnlySpan<byte> domain = "InfiniteGPU:service-key:v1\0"u8;
        var key = Encoding.UTF8.GetBytes(master);
        Span<byte> data = stackalloc byte[544];
        Span<byte> digest = stackalloc byte[32];
        try
        {
            domain.CopyTo(data);
            int length = domain.Length + Encoding.UTF8.GetBytes(secret, data[domain.Length..]);
            HMACSHA256.HashData(key, data[..length], digest);
            return "v1:" + Convert.ToHexString(digest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(data);
            CryptographicOperations.ZeroMemory(digest);
        }
    }
}
