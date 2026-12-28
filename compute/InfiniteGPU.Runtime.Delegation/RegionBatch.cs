using System.Collections.Immutable;
using System.Diagnostics;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Formats.Onnx;

namespace InfiniteGPU.Runtime.Delegation;

/// <summary>Execute a single wide tensor program through bounded physical region grants.</summary>
internal static class RegionBatch
{
    // Keep only compiled layouts and headers until the last physical call.
    private const int MaximumStagingBytes = 32 << 20;

    internal static bool RequiresSplit(TensorRegion region, CancellationToken ct)
    {
        if (region.InputCount > RegionSourceDigests.MaximumPorts || region.Outputs.Length > RegionSourceDigests.MaximumPorts)
            return true;
        if (!region.RequiresManaged) return RegionModel.RequiresCpuSplit(region, ct);
        foreach (var step in region.Steps)
        {
            ct.ThrowIfCancellationRequested();
            if (!ManagedCpu.RequiresManaged(step.Operation)) return true;
        }
        return false;
    }

    internal static async Task<RegionResult> ExecuteAsync(TensorRegion region, IReadOnlyList<byte[]> inputs,
        RegionGraphCache graphs, int remainingCalls, long remainingBytes, decimal unitCost, decimal remainingCost,
        Func<TensorRegion, IReadOnlyList<byte[]>, RegionPackage, CancellationToken, Task<RegionResult>> submit,
        CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        RegionPackage.Validate(region, inputs, ct);
        var (parts, last) = RegionPlanner.SplitForPorts(region, RegionSourceDigests.MaximumPorts, ct,
            RegionModel.CpuImportGroup);
        if (parts.Length > remainingCalls || unitCost * parts.Length > remainingCost)
            throw new RegionLimitException();

        // A later failure to encode, account for a cut, or afford all the round trips must
        // never leave an already paid prefix. Count both directions even on a cache hit.
        var packages = new RegionPackage[parts.Length];
        long staging = 0;
        int steps = 0;
        for (int i = 0; i < parts.Length; ++i)
        {
            ct.ThrowIfCancellationRequested();
            var part = parts[i];
            if (part.First != steps || part.Program.Phase != region.Phase)
                throw new InvalidDataException("Region order or phase changed during partitioning.");
            steps += part.Program.Steps.Length;
            var package = packages[i] = RegionPackage.Describe(part.Program, graphs, ct);
            staging += package.Graph.Length + package.Headers.Sum(h => (long)h.Length);
            if (staging > MaximumStagingBytes)
                throw new NotSupportedException("Region transport metadata exceeds the staging limit.");
            remainingBytes -= package.UploadBytes + package.DownloadBytes;
            if (remainingBytes < 0) throw new RegionLimitException();
        }
        if (steps != region.Steps.Length)
            throw new InvalidDataException("The partition does not cover every operation.");

        var values = new byte[]?[region.Values.Length];
        var shapes = region.HasVariableOutputs ? new ImmutableArray<long>[region.Values.Length] : null;
        for (int i = 0; i < inputs.Count; ++i) values[i] = inputs[i];
        for (int index = 0; index < parts.Length; ++index)
        {
            ct.ThrowIfCancellationRequested();
            var part = parts[index];
            var data = part.Inputs.Select(Read).ToArray();
            RegionPackage.Validate(part.Program, data, ct);
            var result = await submit(part.Program, data, packages[index], ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            part.Program.ValidateOutputs(data, result.Tensors, result.OutputDimensions);
            for (int i = 0; i < part.Outputs.Length; ++i)
            {
                int slot = part.Outputs[i];
                byte[] tensor = result.Tensors[i];
                if (values[slot] != null)
                    throw new InvalidDataException("Invalid intermediate region result.");
                if (part.Program.HasVariableOutputs) shapes![slot] = result.OutputDimensions[i];
                values[slot] = tensor;
            }
            int end = part.First + part.Program.Steps.Length;
            foreach (int id in part.Inputs)
                if (last[id] < end) values[id] = null;
        }
        // Receipts and telemetry belong to each physical grant. Do not attribute
        // a multi-device computation to one of the individual providers.
        var outputs = region.Outputs.Select(id => id < region.InputCount ? Read(id).ToArray() : Read(id)).ToImmutableArray();
        ImmutableArray<ImmutableArray<long>> dimensions = shapes == null ? [] :
            [.. region.Outputs.Select(id => shapes[id].IsDefault ? region.Values[id].Dimensions : shapes[id])];
        region.ValidateOutputs(inputs, outputs, dimensions);
        return new(outputs, new(Processor.Unverified, "Remote"), Stopwatch.GetElapsedTime(start), [])
            { OutputDimensions = dimensions };

        byte[] Read(int id) => values[id] ?? throw new InvalidDataException("Missing region operand.");
    }
}
