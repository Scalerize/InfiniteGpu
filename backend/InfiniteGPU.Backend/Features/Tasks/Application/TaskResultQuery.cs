using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Backend.Features.Tasks.Domain;

namespace InfiniteGPU.Backend.Features.Tasks.Application;

internal interface ITaskResultStore
{
    Task<TaskResult[]> ReadAsync(string owner, Guid taskId, CancellationToken ct);
}

internal interface ITaskAdapterExport
{
    Task WriteAsync(string owner, Guid taskId, Stream destination, CancellationToken ct);
}

internal sealed record TaskResultPartDto(string Reference, string Sha256);

internal sealed record TaskResultFileDto(string Name, string Format, string? FileUrl, string? Payload, string? Sha256,
    TaskResultPartDto[]? NumpyParts, bool Generated, long? Bytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] PinnedTokenDecoder? TextDecoder = null);

internal sealed class TaskResultQuery(ITaskResultStore store)
{
    internal async Task<TaskResultFileDto[]> ReadAsync(string owner, Guid taskId, CancellationToken ct)
    {
        var results = await store.ReadAsync(owner, taskId, ct);
        return results.Select(file =>
        {
            var source = file.Kind == ResultKind.File ? file.Sources.Single() : null;
            return new TaskResultFileDto(file.Name, file.Format, source?.Address.ToString(), file.Payload, source?.Sha256,
                file.Kind == ResultKind.Numpy
                    ? file.Sources.Select(p => new TaskResultPartDto(p.Address.ToString(), p.Sha256!)).ToArray()
                    : null, file.Kind == ResultKind.Adapter, source?.Bytes, file.TextDecoder);
        }).ToArray();
    }
}

internal sealed class TaskResultDownload(ITaskResultStore store, ITaskAdapterExport adapters)
{
    // All stored files go straight to the client. A distributed adapter is assembled only on explicit request.
    internal async Task<bool> WriteAsync(string owner, Guid id, int index, Stream destination, CancellationToken ct)
    {
        if (index != 0) return false;
        var files = await store.ReadAsync(owner, id, ct);
        if (files is not [{ Kind: ResultKind.Adapter }]) return false;
        await adapters.WriteAsync(owner, id, destination, ct);
        return true;
    }
}
