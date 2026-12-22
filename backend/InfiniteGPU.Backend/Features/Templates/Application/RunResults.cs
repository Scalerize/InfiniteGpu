using System.Text.Json;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Compute.Cluster;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record StoredOutput(Guid Id, int Index, string? Value, Guid? LeaseId, bool Language);
internal sealed record StoredActivity(Guid TaskId, string? Name, Guid? TemplateId, int? TemplateVersion, Guid? KeyId,
        bool Synthetic, DateTime CreatedAt, State Status, decimal Maximum, decimal? Charged, int Count);
internal interface IRunHistory
{
    ValueTask<StoredActivity[]> ListAsync(string owner, Guid? templateId, Guid? keyId, int offset, CancellationToken ct);
    ValueTask<StoredOutput[]> ReadAsync(string owner, Guid key, Guid id, int offset, int take, CancellationToken ct);
    Task<bool> CancelAsync(string owner, Guid id, CancellationToken ct);
    string Download(ArtifactAddress address, string owner, Guid lease);
}

internal sealed record RecentRunDto(Guid TaskId, string? Name, Guid? TemplateId, int? TemplateVersion, Guid? KeyId,
    bool Synthetic, DateTime CreatedAt, State Status, int ItemCount, string MaximumUsd, string? ChargedUsd);
internal sealed record RunActivityDto(IEnumerable<RecentRunDto> Items, int? Next);
internal sealed record CancelledRunDto(Guid TaskId, string Status, bool Terminal);
internal sealed record FileResultDto(string Url, string Format);
// Each model declares its own tensor names, types and ranks. Only these values are schema-dependent.
internal sealed record RunItemDto(int Index, IReadOnlyDictionary<string, JsonElement> Outputs);
internal sealed record RunResultsDto(Guid TaskId, Guid? TemplateId, int? TemplateVersion, State Status,
    bool Terminal, bool Synthetic, DateTime CreatedAt, string MaximumUsd, string? ChargedUsd,
    GenerationUsage? Usage, IReadOnlyList<RunItemDto> Items, int? Next);

internal sealed class RunResults(IRunHistory history, ITemplateCatalog templates, RunContext scope)
{
    private sealed record ProviderResult(Tensor[] Outputs);
    private sealed record Tensor(string TensorName, string? PayloadType, JsonElement? Payload, string? FileUrl);
    private sealed record LanguageReport(GenerationUsage? Usage);
    private const int PageSize = 32;

    internal async Task<RunActivityDto> ListAsync(string owner, Guid? templateId, Guid? keyId, int offset, CancellationToken ct)
    {
        if (offset is < 0 or > 100000) throw new AdmissionException(400, "Invalid offset.");
        var rows = await history.ListAsync(owner, templateId, keyId, offset, ct);
        return new RunActivityDto(rows.Take(50).Select(r => new RecentRunDto(
            r.TaskId, r.Name, r.TemplateId, r.TemplateVersion, r.KeyId, r.Synthetic, r.CreatedAt, r.Status,
            Math.Max(1, r.Count), FrozenPrice.Usd(r.Maximum), r.Charged.HasValue ? FrozenPrice.Usd(r.Charged.Value) : null)),
            rows.Length > 50 ? offset + 50 : null);
    }

    internal async Task<CancelledRunDto> CancelAsync(string owner, Guid id, CancellationToken ct)
    {
        var ticket = await templates.TicketAsync(owner, id, ct);
        if (ticket.Status is not (State.Completed or State.Failed) && !await history.CancelAsync(owner, id, ct))
            ticket = await templates.TicketAsync(owner, id, ct);
        if (ticket.Status == State.Completed) throw new AdmissionException(409, "Run already completed.");
        return new CancelledRunDto(id, "Failed", true);
    }

    internal async Task<RunResultsDto> ReadAsync(string owner, Guid id, int offset, CancellationToken ct)
    {
        if (offset is < 0 or > 100000) throw new AdmissionException(400, "Invalid offset.");
        var ticket = await templates.TicketAsync(owner, id, ct);
        bool terminal = ticket.Status is State.Completed or State.Failed;
        var rows = ticket.Status == State.Completed
            ? await history.ReadAsync(owner, scope.KeyId!.Value, id, offset, PageSize + 1, ct) : [];
        var items = new List<RunItemDto>(rows.Length);
        bool more = rows.Length > PageSize;
        GenerationUsage? usage = null;
        foreach (var row in rows.Take(PageSize))
        {
            var outputs = JsonSerializer.Deserialize<ProviderResult>(row.Value ?? "{}", JsonSerializerOptions.Web)?.Outputs
                ?? throw new InvalidDataException("Missing outputs.");
            var fields = new Dictionary<string, JsonElement>(outputs.Length, StringComparer.Ordinal);
            foreach (var output in outputs)
            {
                if (row.Language && output.TensorName == "stage")
                {
                    usage = JsonSerializer.Deserialize<LanguageReport>(Text(output), JsonSerializerOptions.Web)?.Usage;
                    continue;
                }
                if (row.Language && output.TensorName == "texts")
                {
                    var texts = JsonSerializer.Deserialize<string[]>(Text(output)) ?? throw new InvalidDataException("Missing text batch.");
                    // A cooperative language batch lives in a single leader result. The public
                    // cursor still addresses input positions, just as it does for independent jobs.
                    more = texts.Length > offset + PageSize;
                    for (int i = offset; i < Math.Min(texts.Length, offset + PageSize); ++i)
                        items.Add(new RunItemDto(i, new Dictionary<string, JsonElement> { ["text"] = JsonSerializer.SerializeToElement(texts[i]) }));
                    continue;
                }
                if (output.FileUrl is { Length: > 0 } reference)
                {
                    if (!ArtifactReference.TryParse(reference, out var file) || file.TaskId != id ||
                        file.SubtaskId != row.Id || file.FileType != TaskUploadFileType.Output || row.LeaseId == null ||
                        file.InputName != output.TensorName)
                        throw new InvalidDataException("Output does not match the accepted lease.");
                    var result = new FileResultDto(history.Download(file, owner, row.LeaseId.Value), file.FileExtension);
                    fields[output.TensorName] = JsonSerializer.SerializeToElement(result, JsonSerializerOptions.Web);
                }
                else if (output.Payload is { } payload)
                    fields[output.TensorName] = payload.ValueKind == JsonValueKind.String &&
                        string.Equals(output.PayloadType, "Json", StringComparison.OrdinalIgnoreCase)
                        ? JsonSerializer.Deserialize<JsonElement>(Text(output)) : payload;
            }
            if (fields.Count > 0) items.Add(new RunItemDto(row.Index, fields));
        }
        return new RunResultsDto(ticket.TaskId, ticket.TemplateId, ticket.TemplateVersion, ticket.Status, terminal, ticket.Synthetic,
            ticket.CreatedAt, FrozenPrice.Usd(ticket.Maximum), terminal ? FrozenPrice.Usd(ticket.Charged ?? 0m) : null,
            usage, items, more ? offset + PageSize : null);
    }

    private static string Text(Tensor field) => field.Payload is { ValueKind: JsonValueKind.String } text
        ? text.GetString()! : throw new InvalidDataException("Missing text payload.");
}
