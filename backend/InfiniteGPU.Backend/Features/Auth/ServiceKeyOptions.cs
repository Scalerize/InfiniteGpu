using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Auth;

public sealed class ServiceKeyOptions
{
    public const string Section = "ServiceKeys";
    public string? MasterSecret { get; set; }
    public bool MigrateLegacyOnStartup { get; set; }
    [Range(1, 256)] public int MigrationBatchSize { get; set; } = 64;

    internal static bool ValidSecret(string? value) => value is { Length: >= 32 and <= 1024 } &&
        !string.IsNullOrWhiteSpace(value) && !value.StartsWith("@Microsoft.KeyVault(", StringComparison.OrdinalIgnoreCase);
}
