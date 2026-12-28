using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Desktop.Services;

/// <summary>The desktop host owns model acquisition and network access. The
/// isolated process receives one bounded job and, when explicitly assigned,
/// the fixed tensor protocol between its JSON request and response.</summary>
internal static class PipelineWorkerChannel
{
    internal static async Task<JsonDocument> RunAsync(Stream input, Stream output, PipelineParameters job,
        int threads, JsonSerializerOptions serializer, GuidanceSession? guidance, CancellationToken ct,
        ProjectionAdapter? projection = null)
    {
        ct.ThrowIfCancellationRequested();
        if ((job.GuidanceSeat == null) != (guidance == null))
            throw new InvalidDataException("Missing or unexpected guidance channel.");
        var spec = job.Pipeline;
        var limits = spec.Limits ?? new PipelineRuntimeLimits();
        if (spec.CheckpointHeaders != null) job = job with { Pipeline = spec with { CheckpointHeaders = null } };
        var request = JsonSerializer.SerializeToUtf8Bytes(new { threads, parameters = job, projection }, serializer);
        if (request.LongLength > (long)limits.MaxRequestMiB << 20)
            throw new InvalidDataException("Request exceeds server policy.");
        await input.WriteAsync(request, ct);
        await input.WriteAsync("\n"u8.ToArray(), ct);
        await input.FlushAsync(ct);
        if (guidance != null) await guidance.BridgeAsync(output, input, ct);
        return await ReadPipelineResponseAsync(output, limits.MaxOutputMiB << 20, ct);
    }

    private static async Task<JsonDocument> ReadPipelineResponseAsync(Stream stream, int maxOutputBytes, CancellationToken ct)
    {
        using var output = new MemoryStream();
        var block = new byte[65536];
        while (true)
        {
            int length = await stream.ReadAsync(block, ct);
            if (length == 0) break;
            if (output.Length + length > (long)maxOutputBytes + 4096)
                throw new InvalidDataException("Pipeline response exceeds output limit.");
            output.Write(block, 0, length);
        }
        if (output.Length == 0) throw new InvalidDataException("The model worker exited without a result.");
        return JsonDocument.Parse(output.GetBuffer().AsMemory(0, checked((int)output.Length)));
    }
}
