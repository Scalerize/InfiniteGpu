using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Shared.Options;

public sealed class JwtOptions
{
    [Required] public string Key { get; set; } = "";
    [Required] public string Issuer { get; set; } = "";
    [Required] public string Audience { get; set; } = "";
    [Range(1, 30)] public int LifetimeDays { get; set; }
    [Range(1, 60)] public int SessionCacheSeconds { get; set; }
    [Range(64, 65536)] public int MaxCachedSessions { get; set; }
    public bool AcceptLegacySessions { get; set; }
}
