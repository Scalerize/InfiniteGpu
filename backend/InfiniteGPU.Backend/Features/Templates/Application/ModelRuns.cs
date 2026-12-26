using System.Globalization;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record ManualModelRun(TemplateDefinition Definition, ModelRun Run, string? Name = null, Guid? TaskId = null,
    Guid? UploadGroup = null);

internal interface IModelRunWriter
{
    Definition Describe(Guid id, TemplateDefinition definition);
    Task OnnxAsync(string owner, Guid id, string name, TemplateDefinition definition, Submission request, long binaryBytes,
        FrozenPrice price, CancellationToken ct);
    Task LanguageAsync(string owner, LanguageTaskRequest command, CancellationToken ct);
    Task PipelineAsync(string owner, Guid id, string name, TemplateDefinition definition, BoundInputs data,
        ModelSignature signature, PipelineSchedule schedule, FrozenPrice price, CancellationToken ct);
}

internal sealed record StartedRun(Guid TaskId, RunTicket? Ticket = null, bool Replayed = false);
internal sealed class RunDecision
{
    private readonly QuoteDto? _price;
    private readonly StartedRun? _run;
    internal RunDecision(QuoteDto quote) => _price = quote;
    internal RunDecision(StartedRun run) => _run = run;
    internal QuoteDto Price => _price ?? throw new InvalidOperationException("No quote returned.");
    internal StartedRun Run => _run ?? throw new InvalidOperationException("No run returned.");
}

internal sealed class ModelRuns(ITemplateCatalog templates, ManageTemplates editor, ModelInputs inputs,
    ModelInspector inspector, IOptions<PipelineLimits> pipelines, IModelRunWriter writer, LanguageTaskHandler languages, IOptions<RateCard> rates,
    IOptions<InferenceOptions> limits, IOptions<Language.Domain.LanguageOptions> language, RunContext scope, Quotes quotes, DispatchWakeup wakeup)
{
    internal Task<QuoteDto> QuoteTemplateAsync(string owner, Guid id, ModelRun run, CancellationToken ct) =>
        QuoteAsync(FromTemplateAsync(owner, id, null, run, true, ct));

    internal Task<StartedRun> RunTemplateAsync(string owner, Guid id, string? replayKey, ModelRun run, CancellationToken ct) =>
        StartAsync(owner, FromTemplateAsync(owner, id, replayKey, run, false, ct), ct);

    internal Task<QuoteDto> QuoteDirectAsync(string owner, ManualModelRun request, CancellationToken ct) =>
        QuoteAsync(DirectAsync(owner, null, request, true, ct));

    internal Task<StartedRun> RunDirectAsync(string owner, string? replayKey, ManualModelRun request, CancellationToken ct) =>
        StartAsync(owner, DirectAsync(owner, replayKey, request, false, ct), ct);

    private static async Task<QuoteDto> QuoteAsync(Task<RunDecision> action) => (await action).Price;

    // Decimal JSON preserves trailing zeros. Spending ceilings are amounts, so 0.01 and 0.010
    // must share an identity. Keep arbitrary tensor values unchanged.
    private static decimal? NormalizeMaximum(decimal? amount) => amount is decimal value
        ? decimal.Parse(value.ToString("G29", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)
        : null;

    private static ModelRun ReplayBody(ModelRun run) =>
        run with { QuoteId = null, MaxCostUsd = NormalizeMaximum(run.MaxCostUsd) };

    private async Task<StartedRun> StartAsync(string owner, Task<RunDecision> action, CancellationToken ct)
    {
        try { return (await action).Run; }
        catch (AdmissionException ex) when (ex.Status is 409 or 422 && scope.ReplayKey != null && scope.RequestHash != null)
        {
            // Another caller may have committed between replay lookup and validation of single-use uploads.
            if (await templates.ReplayAsync(owner, ct) is { } ticket) return new StartedRun(ticket.TaskId, ticket, true);
            throw;
        }
    }

    private async Task<RunDecision> FromTemplateAsync(string owner, Guid id, string? replayKey, ModelRun run, bool quote, CancellationToken ct)
    {
        var template = await templates.ResolveAsync(owner, id, ct);
        scope.ReplayKey = RequestIdentity.Key(owner, scope.KeyId, "runs", id, replayKey);
        scope.RequestHash = RequestIdentity.Hash(ReplayBody(run));
        if (!quote && await templates.ReplayAsync(owner, ct) is { } ticket) return new RunDecision(new StartedRun(ticket.TaskId, ticket, true));
        if (run.Version.HasValue && run.Version != template.Version)
            throw new AdmissionException(409, "Requested template version is not active.");
        var definition = template.Definition;
        scope.Target = definition.Target;
        if (definition.Source == "pipeline")
        {
            var policy = pipelines.Value;
            definition = definition with
            {
                Inputs = definition.Inputs.Select(field => policy.Apply(definition.Pipeline, field)).ToArray(),
                MaxItems = Math.Min(definition.MaxItems, policy.MaxItems)
            };
            if (definition.MaxNewTokens > policy.MaxNewTokens)
                throw new AdmissionException(422, "This template exceeds the current generation limit.");
        }
        else if (definition.Source == "language")
        {
            var policy = language.Value;
            definition = definition with
            {
                Inputs = definition.Inputs.Select(field => field with { MaxBytes = policy.MaxPromptBytes }).ToArray(),
                MaxItems = Math.Min(definition.MaxItems, policy.MaxInferenceSequences)
            };
        }
        else if (definition.Source == "onnx")
            definition = definition with { MaxItems = Math.Min(definition.MaxItems, limits.Value.MaxItems) };
        return await SubmitAsync(owner, Guid.NewGuid(), template.Name, definition, run, quote, ct);
    }

    private async Task<RunDecision> DirectAsync(string owner, string? replayKey, ManualModelRun request, bool quote, CancellationToken ct)
    {
        if (scope.TemplatesOnly) throw new AdmissionException(403, "Use a template linked to this key.");
        if (request.Run == null || request.Definition == null || request.TaskId == Guid.Empty || request.Name?.Length > 128 ||
            scope.KeyId.HasValue && request.TaskId.HasValue || !scope.KeyId.HasValue && request.UploadGroup.HasValue)
            throw new AdmissionException(422, "Supply the model definition and inputs. Only the desktop can set a task ID.");
        var normalized = request with
        {
            Run = ReplayBody(request.Run),
            Definition = request.Definition with { MaxCostUsd = NormalizeMaximum(request.Definition.MaxCostUsd) }
        };
        if (request.Definition.Target != RunTarget.Network)
            throw new AdmissionException(422, "Only saved templates can specify a destination in the definition.");
        scope.RequestHash = scope.Target switch
        {
            RunTarget.Mixed => RequestIdentity.Hash(new { request = normalized, scope.Mixed }),
            RunTarget.Personal => RequestIdentity.Hash(new { request = normalized, scope.Personal }),
            _ => RequestIdentity.Hash(normalized)
        };
        scope.ReplayKey = RequestIdentity.Key(owner, scope.KeyId, "direct", Guid.Empty, replayKey ?? request.TaskId?.ToString("N"));
        if (!quote && await templates.ReplayAsync(owner, ct) is { } ticket) return new RunDecision(new StartedRun(ticket.TaskId, ticket, true));
        var source = request.Definition;
        if (scope.KeyId.HasValue)
        {
            scope.UploadGroup = request.UploadGroup;
            if (source.Source == "onnx") source = source with { Model = await inputs.ResolveModelAsync(source.Model, ct) };
        }
        var definition = await editor.ValidateAsync(owner, source, ct);
        var name = string.IsNullOrWhiteSpace(request.Name)
            ? definition.Source == "onnx" ? "ONNX inference" : definition.Model : request.Name.Trim();
        return await SubmitAsync(owner, request.TaskId ?? Guid.NewGuid(), name, definition, request.Run, quote, ct);
    }

    private async Task<RunDecision> SubmitAsync(string owner, Guid id, string name, TemplateDefinition definition,
        ModelRun run, bool quote, CancellationToken ct)
    {
        var binding = RequestIdentity.Hash(new { owner, scope.KeyId, scope.TemplateId, scope.Version, definition,
            run.Inputs, run.Items });
        if (!quote) quotes.Apply(run.QuoteId, binding);
        scope.Ceiling = definition.MaxCostUsd is decimal maximum ? Math.Min(maximum, run.MaxCostUsd ?? maximum) : run.MaxCostUsd;
        var data = await inputs.BindAsync(owner, id, definition, run, ct);
        var count = data.Items.Length;
        var card = rates.Value;
        try
        {
            switch (definition.Source)
            {
                case "onnx":
                {
                    var model = writer.Describe(scope.TemplateId ?? scope.UploadGroup ?? id, definition);
                    var items = data.Items.Select(values => model.Inputs.Select(field =>
                    {
                        var value = values[field.TensorName];
                        return field.PayloadType switch
                        {
                            InferencePayloadType.Binary => new TensorBinding(field.TensorName, field.PayloadType, null, value.GetString()),
                            InferencePayloadType.Text => new TensorBinding(field.TensorName, field.PayloadType, value.GetString(), null),
                            _ => new TensorBinding(field.TensorName, field.PayloadType, value.GetRawText(), null)
                        };
                    }).ToArray()).ToArray();
                    var request = InferenceRequest.Create(model, items,
                        limits.Value.MaxBodyMiB << 20, limits.Value.MaxBinaryFiles);
                    var modelBytes = await editor.OnnxWorkloadAsync(owner, definition, ct);
                    var gpu = definition.Resources?.RequiresGpu == true;
                    var price = card.Compute(count, checked((modelBytes + data.MaxBinaryBytes) * count),
                        gpu ? checked(modelBytes * count) : 0, gpu, definition.Resources?.RequiresNpu == true);
                    if (quote) return new RunDecision(quotes.Issue(price, binding));
                    await writer.OnnxAsync(owner, id, name, definition, request, data.MaxBinaryBytes, price, ct);
                    break;
                }
                case "language":
                {
                    var prompts = data.Items.Select(i => i["prompt"].GetString()!).ToArray();
                    var command = new LanguageTaskRequest
                    {
                        TaskId = id, Name = name, Model = definition.Model, Revision = definition.Revision,
                        WorkerCount = definition.WorkerCount, Precision = definition.Precision, ContextTokens = definition.ContextTokens,
                        JsonLines = count > 1, MaxNewTokens = definition.MaxNewTokens,
                        Prompt = count == 1 ? prompts[0] : string.Join('\n', prompts.Select(p => JsonSerializer.Serialize(p)))
                    };
                    if (quote)
                    {
                        var plan = await languages.PreviewAsync(command, owner, ct);
                        return new RunDecision(quotes.Issue(card.Tokens(checked(plan.ContextTokens * count),
                            checked(definition.MaxNewTokens * count), plan.Stages.Sum(s => s.PeakBytes)), binding));
                    }
                    await writer.LanguageAsync(owner, command, ct);
                    break;
                }
                case "pipeline":
                {
                    var signature = await inspector.InspectAsync(owner, new InspectModel(definition.Model, definition.Revision,
                        definition.Pipeline, "pipeline"), ct);
                    signature = ModelInspector.ForInputs(signature, data);
                    bool text = UsesTokenPricing(definition.Pipeline);
                    int Inputs(PipelineRuntimeLimits policy) => text ? data.Items.Sum(row => PromptLimit(row, policy)) : 0;
                    FrozenPrice Budget(long peak, int positions) => text
                        ? card.Tokens(positions, checked(definition.MaxNewTokens * count), checked(peak * count), cpuOnly: true)
                        : card.Compute(count, checked(peak * count), 0, false, false);
                    PipelineRates Rates(PipelineRuntimeLimits policy)
                    {
                        if (scope.Quote is { } accepted)
                            return new(accepted.ConservativeHourly, accepted.ConservativeHourly, accepted.Profile == "cpu");
                        decimal standard = Budget(1, Inputs(policy)).ConservativeHourly;
                        return new(standard, text ? standard : Budget(RateCard.StandardMemoryPerItem + 1, 0).ConservativeHourly);
                    }
                    var schedule = await inspector.PlanAsync(owner, id, definition, signature, data, Rates, ct);
                    // Bound every item by its own text and media positions. The decoder
                    // context also contains output slots, already reserved separately.
                    // Switching between local and cooperative execution keeps the quote.
                    var budget = Budget(schedule.PeakBytes, Inputs(schedule.ExecutionLimits));
                    if (quote) return new RunDecision(quotes.Issue(budget, binding));
                    await writer.PipelineAsync(owner, id, name, definition, data, signature, schedule, budget, ct);
                    break;
                }
                default: throw new NotSupportedException("Unsupported model source.");
            }
        }
        catch (LanguageReplayConflict) { throw new AdmissionException(409, "This request ID is already in use."); }
        wakeup.Signal();
        var result = scope.KeyId.HasValue ? await templates.TicketAsync(owner, id, ct) : null;
        return new RunDecision(new StartedRun(id, result));
    }

    internal static bool UsesTokenPricing(string? pipeline) =>
        pipeline is "text-generation" or "image-text-to-text" or "video-text-to-text" or "text2text-generation";

    internal static int TextPromptLimit(int bytes) => checked(bytes + 64);

    internal static int PromptLimit(Dictionary<string, JsonElement> inputs, PipelineRuntimeLimits? limits = null)
    {
        var inputBytes = (inputs.TryGetValue("prompt", out var value) || inputs.TryGetValue("text", out value))
            && value.ValueKind == JsonValueKind.String ? Encoding.UTF8.GetByteCount(value.GetString()!) : 0;
        if (!inputs.ContainsKey("image") && !inputs.ContainsKey("video")) return TextPromptLimit(inputBytes);
        return checked(inputBytes + (limits?.MediaPromptTokens ?? TextPromptLimit(16384)));
    }
}
