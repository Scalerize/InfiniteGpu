using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Language.Domain;

public sealed class LanguageOptions
{
    // Disables new tool-enabled runs independently of the MCP adapter or local engines.
    public bool EnableTools { get; set; } = true;
    // Measured overhead of the managed host, native runtime and IPC, distinct from the per-PC ceiling.
    [Range(1, int.MaxValue)] public int RuntimeMiB { get; set; } = 192;
    [Range(0, int.MaxValue)] public int VocabularyExpansion { get; set; } = 16;
    [Range(0, int.MaxValue)] public int MatrixWorkspaceMiB { get; set; } = 128;
    [Range(0, 1)] public double MatrixRelativeTolerance { get; set; } = 1e-5;
    [Range(1, 256)] public int MaxWorkers { get; set; }
    [Range(1, 128)] public int MaxSessions { get; set; }
    [Range(1, 262144)] public int MaxPromptBytes { get; set; }
    [Range(2, 16777216)] public int MaxContext { get; set; }
    [Range(1, 8192)] public int ChunkTokens { get; set; }
    [Range(1, 8192)] public int MaxNewTokens { get; set; }
    [Range(1, 1000000)] public int MaxTrainingSteps { get; set; }
    [Range(1, 32)] public int MaxSequencesPerStep { get; set; }
    [Range(1, 4)] public int TrainingConcurrency { get; set; }
    [Range(1, 128)] public int MaxInferenceSequences { get; set; } = 128;
    [Range(1, 4)] public int InferenceConcurrency { get; set; } = 4;
    [Range(1, 1048576)] public int PreferNativeBfloat16MiB { get; set; } = 2048;
    [Range(1, 1024)] public int MaxDatasetMiB { get; set; }
    [Range(1, 512)] public int MaxAdapterRank { get; set; }
    [Range(0, 32768)] public int MaxRelayMiB { get; set; }
    [Range(0, 1048576)] public int MaxHourlyRelayMiB { get; set; }
    [Range(1, 64)] public int FrameMiB { get; set; }
    [Range(1, 600)] public int ConnectSeconds { get; set; }
    [Range(10, 86400)] public int StartupSeconds { get; set; }
    [Range(10, 604800)] public int WorkSeconds { get; set; }
    [Range(1, 3600)] public int IdleSeconds { get; set; }
    [Range(0, 86400)] public int AdditionalTransferSeconds { get; set; }
    [Range(.01, 100000)] public double WeightTransferMbps { get; set; } = 20;
    [Range(1, 32)] public int ConcurrentLookups { get; set; } = 4;
    [Range(1, 300)] public int ModelLookupSeconds { get; set; }
    public bool AllowWeightPhases { get; set; } = true;
    [Range(0, int.MaxValue)] public int PlacementSearchSteps { get; set; } = 65536;
    [Range(1, 256)] public int OfferLimit { get; set; }
    [Range(1, 1440)] public int MaxProfileAgeMinutes { get; set; }
    [Range(1, 8192)] public int MetadataCacheEntries { get; set; }
    [Range(2, 65536)] public int RouteCacheEntries { get; set; } = 4096;
    [Range(1, 120)] public int RouteAgeMinutes { get; set; } = 15;
    [Range(0.1, 10)] public double BandwidthWeight { get; set; } = 1.6;
    [Range(0.1, 10)] public double LatencyWeight { get; set; } = 1.25;
    public int FrameBytes => FrameMiB * 1048576;
}
