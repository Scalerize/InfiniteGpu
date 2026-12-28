using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using Microsoft.Extensions.Options;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Shared.Services;

public interface ITaskResourceEstimator
{
    Task<TaskResourceRequirementsDto> EstimateAsync(
        string ownerId,
        TaskType taskType,
        IEnumerable<string?> artifactUris,
        TaskResourceRequirementsDto? requested,
        CancellationToken cancellationToken);
}

public sealed class TaskResourceEstimator(TaskArtifactStorage storage, IOptions<InferenceOptions>? options = null,
    RunContext? run = null) : ITaskResourceEstimator
{
    private const long Mebibyte = 1024L * 1024L;
    private const long Gibibyte = 1024L * Mebibyte;

    public async Task<TaskResourceRequirementsDto> EstimateAsync(
        string ownerId,
        TaskType taskType,
        IEnumerable<string?> artifactUris,
        TaskResourceRequirementsDto? requested,
        CancellationToken cancellationToken)
    {
        if (requested != null && (requested.RamBytes < 0 || requested.DiskBytes < 0 ||
            !double.IsFinite(requested.MinimumComputeTops) || requested.MinimumComputeTops < 0 ||
            !double.IsFinite(requested.MinimumNetworkMbps) || requested.MinimumNetworkMbps < 0))
            throw new ArgumentException("Invalid resource requirements.");
        var profile = requested?.KernelProfile;
        if (profile != null && (taskType != TaskType.Inference || !profile.IsValid()))
            throw new ArgumentException("Unsupported graph runtime requirements.");
        var keys = artifactUris.Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal)
            .Select(u => ArtifactReference.TryParse(u, out var key) ? key :
                throw new ArgumentException("Only managed task artifacts can be used.")).ToArray();
        if (keys.Length == 0 || keys.Length > 256)
            throw new ArgumentException("Invalid artifact count.");
        var sources = new TaskArtifactStorage.Source[keys.Length];
        var region = run?.Region;
        // Limit outstanding storage requests even for models with hundreds of inputs.
        await Parallel.ForEachAsync(Enumerable.Range(0, keys.Length),
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 4 },
            async (index, token) =>
                sources[index] = region?.Workload?.Reuse?.Includes(index) == true
                    ? await region.PreviousSourceAsync(storage, keys[index], index, ownerId, token)
                    : await storage.DescribeAsync(keys[index], ownerId, token));
        region?.CaptureSources(keys, sources);

        var package = sources[0].Package;
        if (sources.Skip(1).Any(source => source.Package != null) || package != null &&
            (taskType != TaskType.Inference || options == null || package.WeightBytes >
                ((long)options.Value.MaxExternalModelGiB << 30) - package.GraphBytes))
            throw new ArgumentException("The graph and its pinned weights exceed the ONNX package limit.");

        if (taskType == TaskType.Inference && options != null)
        {
            for (int i = 0; i < keys.Length; i++)
                if (keys[i].FileType == TaskUploadFileType.Model && sources[i].Bytes > (long)options.Value.MaxModelMiB << 20)
                    throw new ArgumentException("The ONNX model exceeds the configured size limit.");
        }
        var resolvedBytes = SaturatingSum(sources.Select(s => s.Bytes));
        long modelBytes = checked(sources[0].Bytes + (package?.WeightBytes ?? 0));
        var inputBytes = SaturatingSum(sources.Where((_, i) => keys[i].FileType == TaskUploadFileType.Input).Select(s => s.Bytes));
        long estimatedRam;
        long estimatedDisk;

        if (taskType == TaskType.Train)
        {
            estimatedRam = modelBytes > 0
                ? SaturatingAdd(SaturatingMultiply(modelBytes, 8), SaturatingMultiply(resolvedBytes, 2), Gibibyte)
                : 4 * Gibibyte;
            estimatedDisk = resolvedBytes > 0 ? SaturatingAdd(resolvedBytes, Gibibyte) : 4 * Gibibyte;
        }
        else
        {
            estimatedRam = modelBytes > 0 ? OnnxWorkingSet.Estimate(modelBytes, inputBytes).PeakBytes : Gibibyte;
            estimatedDisk = resolvedBytes > 0 ? SaturatingAdd(resolvedBytes, 256 * Mebibyte) : Gibibyte;
        }

        var safetyFactor = requested?.SafetyFactor is > 0m
            ? Math.Clamp(requested.SafetyFactor, 0.50m, 0.80m)
            : 0.80m;
        return new TaskResourceRequirementsDto
        {
            WorkloadRamBytes = estimatedRam,
            SourceBytes = resolvedBytes,
            InputBytes = inputBytes,
            TrainingProgramBytes = taskType != TaskType.Train ? 0 : sources.Where((_, i) =>
                keys[i].FileType == TaskUploadFileType.Model && keys[i].InputName == "program").Sum(s => s.Bytes),
            OnnxPackage = package,
            KernelProfile = package?.Captured == true ? KernelProfileDto.ForCapture(profile) : profile,
            RamBytes = Math.Max(estimatedRam, requested?.RamBytes ?? 0),
            DiskBytes = Math.Max(estimatedDisk, requested?.DiskBytes ?? 0),
            MinimumComputeTops = Math.Max(0, requested?.MinimumComputeTops ?? 0),
            MinimumNetworkMbps = Math.Max(0, requested?.MinimumNetworkMbps ?? 0),
            SafetyFactor = safetyFactor
        };
    }

    private static long SaturatingSum(IEnumerable<long> values) =>
        values.Aggregate(0L, (current, value) => SaturatingAdd(current, value));

    private static long SaturatingAdd(params long[] values)
    {
        long result = 0;
        foreach (var value in values)
        {
            if (value > 0 && result > long.MaxValue - value)
            {
                return long.MaxValue;
            }
            result += value;
        }
        return result;
    }

    private static long SaturatingMultiply(long value, int multiplier) =>
        value <= 0 ? 0 : value > long.MaxValue / multiplier ? long.MaxValue : value * multiplier;
}
