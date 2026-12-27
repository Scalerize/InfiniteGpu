using System.Security.Cryptography;
using System.Text;

namespace InfiniteGPU.Contracts.Models;

/// <summary>One verified contribution from an earlier terminal of the same backward plan.</summary>
public sealed record SgdContributionDto(Guid SubtaskId, string FileUrl, string Sha256);

/// <summary>Only the last terminal can read prior gradients. Earlier terminals receive
/// the version fingerprint and the ordered ports, without any checkpoint credentials.</summary>
public sealed record SgdMicroBatchDto(Guid PlanId, int Samples, string Version, int MaxBytes,
    SgdContributionDto[] Prior)
{
    public const string Output = "gradient_contribution";
    public const int HeaderBytes = 88;
    public const int TensorHeaderBytes = 12; // IGT1 rank-one byte vector

    public static long WireBytes(long outputBytes) => checked(TensorHeaderBytes + HeaderBytes + outputBytes);

    // Bind payloads to one incarnation of the graph and one optimizer update.
    // The rank, row count and exact port layouts are also checked in the payload.
    public static string Fingerprint(Guid plan, TrainingRoundDto round, string program,
        string terminal, int batches)
    {
        if (plan == Guid.Empty || round.TaskId is not { } task || task == Guid.Empty ||
            round.ExpectedSamples is not > 0 || batches < 2 || batches > round.ExpectedSamples ||
            !TrainingShardPlanner.IsDigest(program) || !TrainingShardPlanner.IsDigest(terminal) ||
            !TrainingShardPlanner.IsDigest(round.ExpectedWorkloadSha256) ||
            !TrainingShardPlanner.IsDigest(round.ExpectedSourceSha256))
            throw new InvalidDataException("A gradient contribution requires a bound plan and dataset.");
        string key = FormattableString.Invariant(
            $"IGSGD001/{task:N}/{plan:N}/{round.Index}/{round.ExpectedSamples}/{batches}/{program}/{terminal}/{round.ExpectedSourceSha256}/{round.ExpectedWorkloadSha256}");
        return Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(key.ToUpperInvariant())));
    }
}
