using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Tasks.Domain;
using InfiniteGPU.Compute.Cluster;
using State = InfiniteGPU.Contracts.Models.TaskStatus;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record StoredOutput(Guid Id, int Index, string? Value, Guid? LeaseId, bool Language, bool Staged);
internal sealed record StoredActivity(Guid TaskId, string? Name, Guid? TemplateId, int? TemplateVersion, Guid? KeyId,
        bool Synthetic, DateTime CreatedAt, State Status, decimal Maximum, decimal? Charged, int Count);
internal interface IRunHistory
{
    ValueTask<StoredActivity[]> ListAsync(string owner, Guid? templateId, Guid? keyId, int offset, CancellationToken ct);
    ValueTask<StoredOutput[]> ReadAsync(string owner, Guid? key, RunTicket ticket, int offset, int take, CancellationToken ct);
    ValueTask<string[]> AdapterUrlsAsync(string owner, Guid? key, Guid id, CancellationToken ct);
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
    GenerationUsage? Usage, IReadOnlyList<RunItemDto> Items, int? Next)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ToolCall[]? ToolCalls { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToolError { get; init; }
}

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
        return await ReadAsync(owner, ticket, offset, ct);
    }

    internal async Task<RunResultsDto> ReadAsync(string owner, RunTicket ticket, int offset, CancellationToken ct)
    {
        var id = ticket.TaskId;
        bool terminal = ticket.Status is State.Completed or State.Failed;
        var rows = ticket.Status == State.Completed && !ticket.Adapter
            ? await history.ReadAsync(owner, scope.KeyId, ticket, offset, PageSize + 1, ct) : [];
        var items = new List<RunItemDto>(rows.Length);
        if (ticket.Status == State.Completed && ticket.Adapter && offset == 0)
        {
            // A LoRA adapter is one logical result irrespective of its number of files.
            var urls = await history.AdapterUrlsAsync(owner, scope.KeyId, id, ct);
            var parts = new Dictionary<string, JsonElement>(urls.Length, StringComparer.Ordinal);
            for (int i = 0; i < urls.Length; i++)
                parts.Add(i == 0 ? "adapter" : FormattableString.Invariant($"adapter_{i}"),
                    JsonSerializer.SerializeToElement(new FileResultDto(urls[i], "safetensors"), JsonSerializerOptions.Web));
            items.Add(new RunItemDto(0, parts));
        }
        bool more = rows.Length > PageSize;
        GenerationUsage? usage = null;
        foreach (var row in rows.Take(PageSize))
        {
            if (ticket.Training &&
                FinalCheckpoint.Read(id, row.Id, row.Staged ? -1 : row.Index, row.Value) is { } source)
            {
                if (row.LeaseId is not Guid lease) throw new InvalidDataException("Missing checkpoint lease.");
                var checkpoint = new FileResultDto(history.Download(source.Address, owner, lease), source.Address.FileExtension);
                items.Add(new RunItemDto(0, new Dictionary<string, JsonElement>
                {
                    [FinalCheckpoint.Name] = JsonSerializer.SerializeToElement(checkpoint, JsonSerializerOptions.Web)
                }));
                continue;
            }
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
        var resultDto = new RunResultsDto(ticket.TaskId, ticket.TemplateId, ticket.TemplateVersion, ticket.Status, terminal, ticket.Synthetic,
            ticket.CreatedAt, FrozenPrice.Usd(ticket.Maximum), terminal ? FrozenPrice.Usd(ticket.Charged ?? 0m) : null,
            usage, items, more ? offset + PageSize : null);
        if (ticket.ToolRootId == null || ticket.ToolPolicyJson == null || offset != 0 || ticket.Status != State.Completed)
            return resultDto;
        var policy = JsonSerializer.Deserialize<ToolPolicy>(ticket.ToolPolicyJson, JsonSerializerOptions.Web)!;
        if (!ToolProtocol.CanRead(policy.Version) || items.Count != 1 || usage?.FinishReasons is not [var finish] ||
            usage.PromptTokensBySequence is not [> 0] || usage.EndTokenIds is not [var end] || finish == "stop" && !end.HasValue ||
            !items[0].Outputs.TryGetValue("text", out var outputText) || outputText.ValueKind != JsonValueKind.String)
            return resultDto with { Items = [], ToolError = "Unverified tool output." };
        try
        {
            var calls = ToolProtocol.Extract(id, outputText.GetString()!, finish, policy.Tools, policy.Choice, policy.Parallel, policy.Version);
            return calls == null ? resultDto : resultDto with { Items = [], ToolCalls = calls };
        }
        catch (CompletionError error)
        {
            return resultDto with { Items = [], ToolError = error.Message };
        }
    }

    internal static string? ContextText(string? value, bool cooperative)
    {
        if (value == null) return null;
        var outputs = JsonSerializer.Deserialize<ProviderResult>(value, JsonSerializerOptions.Web)?.Outputs;
        if (outputs == null) return null;
        foreach (var output in outputs)
        {
            if (cooperative && output.TensorName == "texts")
                return JsonSerializer.Deserialize<string[]>(Text(output))?.FirstOrDefault();
            if (!cooperative && output.Payload is { ValueKind: JsonValueKind.String } text && output.FileUrl == null)
                return text.GetString();
        }
        return null;
    }

    private static string Text(Tensor field) => field.Payload is { ValueKind: JsonValueKind.String } text
        ? text.GetString()! : throw new InvalidDataException("Missing text payload.");
}
