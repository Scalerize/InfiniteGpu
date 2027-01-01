using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.Dispatch.Application;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Domain;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record ManualModelRun(TemplateDefinition Definition, ModelRun Run, string? Name = null, Guid? TaskId = null,
    Guid? UploadGroup = null)
{
    // Account routes select the destination, never the request body. Reject a conflicting
    // destination during binding, even when followed by a second property. Do not change replay hashes.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public RunTarget Target
    {
        get => RunTarget.Network;
        init
        {
            if (value != RunTarget.Network)
                throw new JsonException("Use the desktop route to select personal or mixed execution.");
        }
    }
}

internal interface IModelRunWriter
{
    Definition Describe(Guid id, TemplateDefinition definition);
    Task OnnxAsync(string owner, Guid id, string name, TemplateDefinition definition, Submission request, OnnxWorkingSet memory,
        FrozenPrice price, CancellationToken ct);
    Task LanguageAsync(string owner, DecoderSubmission decoder, CancellationToken ct);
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

internal sealed partial class ModelRuns(ITemplateCatalog templates, ManageTemplates editor, ModelInputs inputs, RunResults results,
    ModelInspector inspector, IOptions<PipelineLimits> pipelines, IModelRunWriter writer, LanguageTaskHandler languages, IOptions<RateCard> rates,
    IOptions<InferenceOptions> limits, IOptions<Language.Domain.LanguageOptions> language, RunContext scope, Quotes quotes,
    DispatchWakeup wakeup, ILogger<ModelRuns> logger)
{
    [LoggerMessage(4610, LogLevel.Debug,
        "Tool request {Trace} phase {Phase} status {Status} results {Count} duration {ElapsedMs} ms")]
    private static partial void Preparation(ILogger logger, string? trace, string phase, int status, int count, double elapsedMs);

    private async Task<ModelRun> WithToolsAsync(string owner, Guid id, TemplateDefinition definition, ModelRun run,
        bool quote, CancellationToken ct)
    {
        var start = Stopwatch.GetTimestamp();
        var status = 200;
        try
        {
            return await ToolConversation.PrepareAsync(owner, id, definition, run, scope, templates, results, ct);
        }
        catch (AdmissionException error) { status = error.Status; throw; }
        catch (KeyNotFoundException) { status = 404; throw; }
        catch (OperationCanceledException) { status = 499; throw; }
        catch { status = 500; throw; }
        finally
        {
            if (logger.IsEnabled(LogLevel.Debug))
                Preparation(logger, Activity.Current?.TraceId.ToString(), quote ? "prepare-quote" : "prepare-run",
                    status, run.ToolResponse?.Results?.Length ?? 0, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    internal Task<QuoteDto> QuoteTemplateAsync(string owner, Guid id, ModelRun run, CancellationToken ct) =>
        QuoteAsync(FromTemplateAsync(owner, id, null, run, true, ct));

    internal Task<StartedRun> RunTemplateAsync(string owner, Guid id, string? replayKey, ModelRun run, CancellationToken ct) =>
        StartAsync(owner, FromTemplateAsync(owner, id, replayKey, run, false, ct), ct);

    internal Task<QuoteDto> QuoteDirectAsync(string owner, ManualModelRun request, CancellationToken ct) =>
        QuoteAsync(DirectAsync(owner, null, request, true, ct));

    internal Task<StartedRun> RunDirectAsync(string owner, string? replayKey, ManualModelRun request, CancellationToken ct) =>
        StartAsync(owner, DirectAsync(owner, replayKey, request, false, ct), ct);

    private static async Task<QuoteDto> QuoteAsync(Task<RunDecision> action) => (await action).Price;

    private static ModelRun ReplayBody(ModelRun run) =>
        run with { QuoteId = null, MaxCostUsd = MaximumCostIdentity.Normalize(run.MaxCostUsd) };

    internal Task<RunTicket?> ReplayStudioStepAsync(string owner, Guid id, string key, ModelRun run, CancellationToken ct)
    {
        scope.ReplayKey = RequestIdentity.Key(owner, null, "runs", id, key);
        scope.RequestHash = RequestIdentity.Hash(ReplayBody(run));
        return templates.ReplayAsync(owner, ct);
    }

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
        if (scope.StudioTurn == null)
        {
            if (run.EnabledTools != null || definition.ToolPolicy != null)
                throw new AdmissionException(422, "Supply the requester functions in tools.");
            if (run.Tools is { Length: > 0 } && !definition.AllowTools)
                throw new AdmissionException(422, "This template does not allow tools.");
        }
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
            Definition = request.Definition with { MaxCostUsd = MaximumCostIdentity.Normalize(request.Definition.MaxCostUsd) }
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
        // The quote and the replay key must bind the same numeric budget.
        var source = normalized.Definition;
        if (scope.KeyId.HasValue)
        {
            scope.UploadGroup = request.UploadGroup;
            if (source.Source == "onnx") source = source with { Model = await inputs.ResolveModelAsync(source.Model, ct) };
        }
        if (request.Run.Tools is { Length: > 0 }) source = source with { AllowTools = true };
        var definition = await editor.ValidateAsync(owner, source, ct);
        var name = string.IsNullOrWhiteSpace(request.Name)
            ? definition.Source == "onnx" ? "ONNX inference" : definition.Model : request.Name.Trim();
        return await SubmitAsync(owner, request.TaskId ?? Guid.NewGuid(), name, definition, request.Run, quote, ct);
    }

    private async Task<RunDecision> SubmitAsync(string owner, Guid id, string name, TemplateDefinition definition,
        ModelRun run, bool quote, CancellationToken ct)
    {
        // The effective catalog is scoped to this request. Never write it into a template version.
        if (run.Tools is { Length: > 0 } supplied)
        {
            if (scope.StudioTurn != null || !definition.AllowTools || definition.ToolPolicy != null || run.EnabledTools != null)
                throw new AdmissionException(422, "This request cannot supply a tool catalog.");
            definition = definition with { ToolPolicy = new ToolPolicy(supplied) };
        }
        if (definition.ToolPolicy != null && !inspector.AllowsTools(definition.Model, definition.Revision, definition.Pipeline) &&
            (run.EnabledTools is not { Length: 0 } || run.ToolResponse != null))
            throw new AdmissionException(422, "Tool calling is disabled on this service.");
        var binding = definition.ToolPolicy == null
            ? RequestIdentity.Hash(new { owner, scope.KeyId, scope.TemplateId, scope.Version, definition, run.Inputs, run.Items })
            : RequestIdentity.Hash(new { owner, scope.KeyId, scope.TemplateId, scope.Version, definition,
                run = ReplayBody(run), scope.StudioTurn?.ConversationId, scope.StudioTurn?.RequestId });
        if (definition.ToolPolicy != null || run.EnabledTools != null || run.ToolResponse != null)
            run = await WithToolsAsync(owner, id, definition, run, quote, ct);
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
                    var price = card.Compute(count, checked((modelBytes + data.MaxBinaryBytes) * count), 0, false, false);
                    if (quote) return new RunDecision(quotes.Issue(price, binding));
                    await writer.OnnxAsync(owner, id, name, definition, request,
                        new OnnxWorkingSet(modelBytes, data.MaxBinaryBytes), price, ct);
                    break;
                }
                case "language":
                case "pipeline":
                {
                    var model = definition.Source == "pipeline" ? await inspector.SelectAsync(definition, data, ct) : null;
                    if (DecoderSubmission.Create(id, name, definition, data, model, language.Value) is { } decoder)
                    {
                        if (quote)
                        {
                            var plan = await languages.PreviewAsync(decoder.Command, owner, decoder.Pipeline, ct);
                            return new RunDecision(quotes.Issue(plan.Inference(card, definition.MaxNewTokens, decoder.Pipeline),
                                binding));
                        }
                        await writer.LanguageAsync(owner, decoder, ct);
                        break;
                    }
                    if (model == null) throw new InvalidDataException("Missing pipeline for the selected operation.");
                    var signature = model.Signature;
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
                    var schedule = await inspector.PlanAsync(owner, id, definition, model, data, Rates, ct);
                    // Bound every item by its own text and media positions. The decoder
                    // context also contains output slots, already reserved separately.
                    // Switching between local and cooperative execution keeps the quote.
                    var budget = Budget(schedule.PeakBytes, Inputs(schedule.ExecutionLimits));
                    if (quote) return new RunDecision(quotes.Issue(budget, binding) with { Guidance = schedule.Guidance });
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
        pipeline is "text-generation" or "text2text-generation" || MediaPlanning.GeneratesFromVisualInput(pipeline);

    internal static int TextPromptLimit(int bytes) => checked(bytes + 64);

    internal static int PromptLimit(Dictionary<string, JsonElement> inputs, PipelineRuntimeLimits? limits = null)
    {
        var inputBytes = (inputs.TryGetValue("prompt", out var value) || inputs.TryGetValue("text", out value))
            && value.ValueKind == JsonValueKind.String ? Encoding.UTF8.GetByteCount(value.GetString()!) : 0;
        if (!inputs.ContainsKey("image") && !inputs.ContainsKey("video")) return TextPromptLimit(inputBytes);
        return checked(inputBytes + (limits?.MediaPromptTokens ?? TextPromptLimit(16384)));
    }
}
