using InfiniteGPU.Backend.Features.Pricing.Application;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Backend.Data;
using InfiniteGPU.Backend.Features.Auth.Infrastructure;

namespace InfiniteGPU.Backend.Shared.Services;

public sealed partial class ApiKeyAuthenticationService(AppDbContext db, TimeProvider time, ApiKeyProtector? protector = null,
    RunContext? context = null, ILogger<ApiKeyAuthenticationService>? logger = null)
{
    internal RunContext Scope { get; } = context ?? new RunContext();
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

    internal async Task<string?> AuthenticateAsync(string value, CancellationToken ct)
    {
        if (value is not { Length: > 0 and <= 128 } || value.Any(char.IsControl) ||
            value.StartsWith("v1:", StringComparison.OrdinalIgnoreCase)) return Reject("InvalidHeader");
        var now = time.GetUtcNow().UtcDateTime;
        // A normal request sends only its fingerprint to SQL Server. Check historical plaintext
        // separately on a miss while serving installations that have not opted into migration.
        var digest = protector?.Fingerprint(value);
        var key = digest == null ? null : await ApiKeyStore.Active(db, digest, now, ct);
        if (key == null && protector?.MigrationEnabled != true)
            key = await ApiKeyStore.Active(db, value, now, ct);
        if (key == null || !Exact(key.Value, key.Value.StartsWith("v1:", StringComparison.Ordinal) ? digest ?? "" : value) ||
            Scope.KeyId.HasValue && Scope.KeyId != key.Id) return Reject("InactiveOrUnknown");
        Scope.KeyId = key.Id;
        Scope.TemplatesOnly = key.TemplatesOnly;
        Scope.Synthetic = key.Synthetic;
        await ApiKeyStore.TouchAsync(db, key, now, now.AddMinutes(-5), ct);
        if (logger != null) Authenticated(logger);
        return key.Owner;
    }

    public Task<string?> GetLatestAsync(string owner, CancellationToken ct) => protector?.MigrationEnabled == true
        ? Task.FromResult<string?>(null) : ApiKeyStore.Latest(db, owner, time.GetUtcNow().UtcDateTime, ct);

    private string? Reject(string reason)
    {
        if (logger != null) Denied(logger, reason);
        return null;
    }

    [LoggerMessage(7335, LogLevel.Debug, "API credential accepted")]
    private static partial void Authenticated(ILogger logger);

    [LoggerMessage(7336, LogLevel.Information, "API credential rejected with {Reason}")]
    private static partial void Denied(ILogger logger, string reason);
}
