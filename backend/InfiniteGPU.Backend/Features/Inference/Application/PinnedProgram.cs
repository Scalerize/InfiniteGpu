using System.Diagnostics.CodeAnalysis;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Inference.Application;

/// <summary>One identity rule for a pinned inference graph or the frozen state of its derivative.</summary>
internal static class PinnedProgram
{
    internal static bool Valid([NotNullWhen(true)] OnnxPackageDto? package, long bytes) =>
        package is { GraphBytes: > 0 and <= OnnxPackageDto.MaxGraphBytes, WeightBytes: > 0,
            File.Length: > 0 and <= 1024 } && package.GraphBytes == bytes &&
        HubRevision.ValidName(package.Repository) && HubRevision.ValidCommit(package.Revision) &&
        HubClient.IsGraphPath(package.File) && (!package.Captured || HubGraph.IsCapture(package.File, package.Digest)) &&
        HubGraph.ValidOrigins(package.Captured, package.WeightOrigins) &&
        (package.TextDecoder == null || package.Captured && package.TextDecoder.IsValid()) &&
        (package.Digest == null || package.Digest.Length == 64 && package.Digest.All(char.IsAsciiHexDigit));

    internal static bool ValidForTraining(CapturedSgdDto capture, int maximumGiB)
    {
        if (capture.Weights is not { } package) return true;
        return package is { Captured: true, TextDecoder: null } && package.Digest == capture.ProgramSha256 &&
            Valid(package, package.GraphBytes) && maximumGiB > 0 &&
            package.WeightBytes <= ((long)maximumGiB << 30) - package.GraphBytes;
    }
}
