namespace InfiniteGPU.Contracts.Models;

/// <summary>Wire bounds, distinct from the service's configurable defaults for new quotes.</summary>
public static class RegionLimits
{
    public const int CallCeiling = 65_536;
    public const int OperationCeiling = 16_777_216;
}

/// <summary>Null quotas request the current service limits. Explicit lower quotas may never be increased.</summary>
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record RegionQuoteRequest(int? MaxCalls, long MaxTransferBytes, int DurationSeconds,
    string ScopeSha256)
{
    public int? MaxOperations { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TrainingPhases { get; init; }
}

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record RegionQuoteDto(string QuoteId, DateTimeOffset ExpiresAtUtc, RunTarget Target,
    string UnitPriceUsd, string MaximumUsd, string ScopeSha256, int MaxCalls, int MaxOperations)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int RegionReuseVersion { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReuseSources { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool TrainingPhases { get; init; }
}

/// <summary>Placement hints only. These values never authorize access, payment or a smaller memory reservation.</summary>
public sealed record RegionWorkload(long Operations, long TensorBytes, int Steps, bool Float32Only)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public Fp32Workload Arithmetic { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PortableProfile { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Phase { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? InputSha256 { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RegionSourceDigests? Sources { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RegionSourceReuse? Reuse { get; init; }

    public static bool AllowsPhase(bool training, string? phase, int sequence) => sequence > 0 &&
        (training ? phase == "forward" || phase == "backward" && sequence > 1 : phase == "inference");

    public bool FitsPortableRegion() => Phase is "inference" or "forward" or "backward" &&
        RegionProgramLimits.Fits(Operations, TensorBytes, Steps);
}

public sealed record RegionSubmission<T>(string QuoteId, int Sequence, long MaxOutputBytes, T Task,
    RegionWorkload? Workload = null);

public sealed record RegionCloseRequest(string QuoteId);
