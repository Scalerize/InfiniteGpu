using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Dispatch.Infrastructure;

public sealed partial class DispatchStore
{
    /// <summary>Add public header bytes only to a detached assignment. If it is too large, the worker
    /// requests exact header ranges from the original repository instead.</summary>
    internal static string AttachCheckpointHeaders(string parameters, string modelUri, IReadOnlyDictionary<string, byte[]> headers)
    {
        if (headers.Count == 0 || parameters.Length >= ClusterProtocol.ControlBytes) return parameters;
        var job = JsonSerializer.Deserialize<PipelineParameters>(parameters, Json);
        if (job is not { Pipeline: { } pipeline, Assembly: null } ||
            modelUri != Compute.Hub.ComponentSelection.Uri(pipeline.Model, pipeline.Revision, pipeline.ComponentPins, pipeline.Adapter))
            return parameters;
        long limit = Math.Min(ClusterProtocol.ControlBytes, (long)(pipeline.Limits?.MaxRequestMiB ?? 2) << 20);
        if (parameters.Length + headers.Values.Sum(bytes => bytes.LongLength) > limit) return parameters;
        string enriched = JsonSerializer.Serialize(job with { Pipeline = pipeline with { CheckpointHeaders = headers } }, Json);
        // ParametersJson itself is a string in the notification, including escaped quotes and base64.
        return enriched.Length < limit && JsonEncodedText.Encode(enriched).EncodedUtf8Bytes.Length + 2 <= limit
            ? enriched : parameters;
    }
}
