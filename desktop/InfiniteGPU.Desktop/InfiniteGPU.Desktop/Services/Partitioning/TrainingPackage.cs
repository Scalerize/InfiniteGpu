using System;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static class TrainingPackage
{
    internal static void Verify(CaptureManifest proof, OnnxPackageDto? package)
    {
        if (proof.TrainingArtifacts?.Frozen == null && package == null) return;
        if (proof.TrainingArtifacts?.Frozen == null || package is not
                { Captured: true, TextDecoder: null, WeightBytes: > 0 } ||
            package.GraphBytes != proof.Graph.Bytes || package.Digest != proof.Graph.Sha256 ||
            package.Revision != proof.Source.Revision || !HubGraph.IsCapture(package.File, package.Digest) ||
            !HubGraph.ValidOrigins(true, package.WeightOrigins) || !HubRevision.ValidName(package.Repository) ||
            !HubRevision.ValidCommit(package.Revision))
            throw new InvalidDataException("This derivative requires its pinned base.");
    }

    internal static bool Matches(OnnxPackageDto weights, OnnxPackageDto? expected) =>
        expected != null && (expected with { WeightOrigins = null }) == (weights with { WeightOrigins = null }) &&
        (expected.WeightOrigins ?? []).SequenceEqual(weights.WeightOrigins ?? [], StringComparer.Ordinal);
}
