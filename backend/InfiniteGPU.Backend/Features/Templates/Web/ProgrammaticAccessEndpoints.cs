using InfiniteGPU.Backend.Features.Dispatch.Application;
using FluentValidation;
using InfiniteGPU.Backend.Features.Language.Application;
using InfiniteGPU.Backend.Features.Language.Web;
using InfiniteGPU.Backend.Features.Tasks.Commands;
using InfiniteGPU.Backend.Features.Tasks.Endpoints;
using InfiniteGPU.Backend.Features.Tasks.Handlers;
using InfiniteGPU.Backend.Features.Tasks.Infrastructure;
using InfiniteGPU.Backend.Features.Tasks.Application;
using Microsoft.AspNetCore.Http.HttpResults;
using System.Security.Claims;
using InfiniteGPU.Backend.Data.Entities;
using InfiniteGPU.Backend.Features.Finance;
using InfiniteGPU.Backend.Features.Inference.Application;
using InfiniteGPU.Backend.Features.Inference.Domain;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Web;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Backend.Features.Templates.Infrastructure;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Compute.Hub;
using Microsoft.AspNetCore.Http.Metadata;
using State = InfiniteGPU.Contracts.Models.TaskStatus;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Templates.Web;

public static partial class ProgrammaticAccess
{
    internal const string BrowserPolicy = "inference-examples";

    public static void AddProgrammaticAccess(this IServiceCollection services, IConfiguration config)
    {
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<PipelineLimits>>().Value.HubPolicy);
        services.AddOptions<PipelineLimits>().Bind(config.GetSection("TaskLimits:Pipelines"))
            .ValidateDataAnnotations()
            .Validate(p => p.PinnedComponents != null && p.PinnedComponents.All(c =>
                !string.IsNullOrWhiteSpace(c.Key) && InfiniteGPU.Compute.Hub.ComponentSource.Valid(c.Value)),
                "Pin each component to owner/model@commit/file.safetensors or owner/model@commit/config.json.")
            .Validate(p => p.MeshResolution != 1, "A mesh needs at least two samples per axis.")
            .Validate(p => p.MinSampleRateHz <= p.MaxSampleRateHz, "Invalid pipeline sample rate range.")
            .ValidateOnStart();
        services.AddScoped<TaskEvidence>();
        services.AddOptions<QuoteSettings>().BindConfiguration("Pricing:Quotes")
            .Validate(q => q.Capacity is >= 1 and <= 100000 && q.LifetimeMinutes is >= 1 and <= 60,
                "Check Pricing:Quotes:Capacity and Pricing:Quotes:LifetimeMinutes.")
            .ValidateOnStart();
        services.AddSingleton<QuoteCache>();
        services.AddSingleton<OnnxWorkloadCache>();
        services.AddOptions<PipelineMetadataOptions>().BindConfiguration("PipelineMetadata")
            .ValidateDataAnnotations().ValidateOnStart();
        services.AddSingleton<PipelineMetadataCache>();
        services.AddSingleton<PipelineCheckpointHeaders>(provider =>
            provider.GetRequiredService<PipelineMetadataCache>().CheckpointHeaders);
        services.AddScoped<Quotes>();
        services.AddScoped<TrainingPrices>();
        services.AddScoped<ITrainingPrices>(sp => sp.GetRequiredService<TrainingPrices>());
        services.AddScoped<ITemplateAdministration, TemplateAdministration>();
        services.AddScoped<ITemplateCatalog>(sp => sp.GetRequiredService<TemplateStore>());
        services.AddScoped<IModelRunWriter, ModelRunWriter>();
        services.AddScoped<Studio.StudioService>();
        services.AddScoped<IRunHistory, RunHistory>();
        services.AddScoped<IModelCatalogReader, ModelCatalogReader>();
        services.AddScoped<IPipelineCapacityReader, PipelineCapacityReader>();
        services.AddScoped<IWaitingInference, WaitingInference>();
        services.AddSingleton<IActivationLinkBudget, ActivationLinkBudget>();
        services.AddScoped<ModelInspector>();
        services.AddScoped<ManageTemplates>();
        services.AddScoped<ModelInputs>();
        services.AddScoped<ModelRuns>();
        services.AddScoped<RunResults>();
        var origins = config.GetRequiredSection("Frontend").Get<FrontendOptions>()!.NetworkStatsOrigins;
        services.AddCors(options => options.AddPolicy(BrowserPolicy, policy => policy.WithOrigins(origins)
            .WithMethods("POST", "GET", "DELETE")
            .WithHeaders("Authorization", "Content-Type", "Prefer", "Idempotency-Key")
            .WithExposedHeaders("Location", "Retry-After").SetPreflightMaxAge(TimeSpan.FromMinutes(10))));
    }

    private static string Owner(HttpContext http) => http.User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? throw new UnauthorizedAccessException();
    private static string? Replay(HttpContext http) =>
        http.Request.Headers["Idempotency-Key"].Count > 1 ? throw new ArgumentException("Supply only one idempotency key.")
            : http.Request.Headers["Idempotency-Key"].FirstOrDefault();

    public static void MapProgrammaticAccess(this IEndpointRouteBuilder endpoints)
    {
        var config = endpoints.ServiceProvider.GetRequiredService<IOptions<InferenceOptions>>().Value;
        var body = new RequestSizeLimitAttribute(config.MaxBodyMiB << 20);
        var app = endpoints.MapGroup("/api").WithTags("Programmatic access").RequireAuthorization()
            .WithMetadata(body).AddEndpointFilter(TranslateAsync);
        Errors(app);
        Evidence(app.MapGroup("/tasks"));
        MapStudio(app);
        var manage = app.MapGroup("/request-templates");
        manage.MapGet("", ListAsync);
        manage.MapGet("/{id:guid}", ReadAsync);
        manage.MapPost("", CreateAsync).WithMetadata(new Mutation("CreateTemplate"));
        manage.MapPatch("/{id:guid}", EditAsync).WithMetadata(new Mutation("EditTemplate"));
        manage.MapPost("/{id:guid}/publish", PublishAsync).WithMetadata(new Mutation("PublishTemplate"));
        manage.MapPost("/{id:guid}/pause", PauseAsync).WithMetadata(new Mutation("PauseTemplate"));
        manage.MapPost("/{id:guid}/archive", ArchiveAsync).WithMetadata(new Mutation("ArchiveTemplate"));
        // Only expose request settings. Never return the entire host configuration.
        app.MapGet("/task-limits", (IOptions<PipelineLimits> pipelines,
            IOptions<Language.Domain.LanguageOptions> language) =>
        {
            var p = pipelines.Value;
            var l = language.Value;
            return new
            {
                pipelines = new { p.MaxLabels, p.MaxLabelCharacters, p.MaxWordBoxes, p.MaxWordBytes,
                    p.MaxItems, p.MaxNewTokens, p.MaxStages },
                language = new { l.MaxWorkers, l.MaxPromptBytes, l.MaxContext, l.MaxNewTokens,
                    l.MaxInferenceSequences, l.MaxDatasetMiB, l.MaxTrainingSteps, l.MaxSequencesPerStep, l.MaxAdapterRank },
                onnx = new { config.MaxModelMiB, config.MaxExternalModelGiB, config.MaxInputMiB, config.MaxStages, config.MaxMicroBatches,
                    config.MaxStageRuns, config.MaxItems, config.MaxTrainingWorkers, config.MaxTensorTextMiB,
                    config.MaxEpochs, config.MaxLocalEpochs, config.MaxGradientAccumulationSteps, config.MaxTrainingSteps },
                inference = new { config.MaxBodyMiB, config.MaxBinaryFiles }
            };
        });
        app.MapGet("/api-activity", ActivityAsync);
        app.MapPost("/models/inspect", InspectAsync);
        app.MapPost("/quotes", Preview);
        app.MapPost("/tasks/training/quote", TrainingQuote);
        app.MapPost("/model-runs/quote", DirectQuoteAsync);
        app.MapPost("/model-runs", DesktopRunAsync).WithMetadata(new Mutation("RunDesktop"));
        foreach (var (prefix, target) in DesktopRunRoutes.Targets)
        {
            var destination = app.MapDesktopRuns($"/{prefix}", target);
            destination.MapPost("/tasks/training/quote", TrainingQuote);
            destination.MapPost("/model-runs/quote", DirectQuoteAsync);
            destination.MapPost("/model-runs", DesktopRunAsync).WithMetadata(new Mutation(target == RunTarget.Personal ? "RunPersonal" : "RunMixed"));
        }
        endpoints.MapGet("/api/pricing", Pricing).AllowAnonymous()
            .RequireCors("public-network-stats").RequireRateLimiting("public-network-stats");

        var api = endpoints.MapGroup("/v1").WithTags("Inference runs")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = CompletionAuthentication.SchemeName })
            .RequireRateLimiting("completion-api").RequireCors(BrowserPolicy).WithMetadata(body).AddEndpointFilter(TranslateAsync);
        Errors(api);
        Evidence(api.MapGroup("/runs"));
        api.MapGet("/key", Key);
        var tasks = api.MapGroup("/tasks").RequireAuthorization(policy => policy.RequireAssertion(context =>
            context.Resource is HttpContext http &&
            http.RequestServices.GetRequiredService<RunContext>() is { KeyId: not null, TemplatesOnly: false }));
        tasks.MapPost("/training/quote", PublicTrainingQuote);
        tasks.MapPost("/upload-url", TaskEndpoints.GenerateTaskUploadUrlAsync).WithMetadata(new Mutation("StageTaskInput"));
        tasks.MapPost("/plan", PreviewTaskAsync).Produces<Contracts.Models.LanguagePlanDto>();
        tasks.MapPost("/create", CreateTaskAsync).WithMetadata(new Mutation("CreateTask"))
            .Produces<Contracts.Models.TaskDto>(StatusCodes.Status201Created);
        api.MapPost("/uploads", UploadsAsync).WithMetadata(new Mutation("StageUploadGroup"));
        var published = api.MapGroup("/templates/{id:guid}");
        published.MapGet("", SignatureAsync);
        published.MapPost("/inputs", InputsAsync).WithMetadata(new Mutation("StageTemplateInput"));
        published.MapPost("/quotes", TemplateQuoteAsync);
        published.MapPost("/runs", TemplateRunAsync).WithMetadata(new Mutation("RunTemplate"));
        api.MapPost("/models/inspect", InspectApiAsync);
        api.MapPost("/quotes", DirectQuoteAsync);
        api.MapPost("/runs", DirectRunAsync).WithMetadata(new Mutation("RunDirect"));
        api.MapGet("/runs/{id:guid}", ResultsAsync);
        api.MapPost("/runs/{id:guid}/cancel", CancelAsync).WithMetadata(new Mutation("CancelRun"));
    }

    private sealed record KeyDto(Guid? KeyId, bool TemplatesOnly, bool Synthetic);
    private sealed record Mutation(string Operation);
    private sealed record ErrorDto(string Error,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? Code = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ModelAlternatives? Alternatives = null);
    private sealed record PriceDto(string Version, string InputPerMillion, string OutputPerMillion,
        string CpuPerThousand, string GpuPerThousand, string PayoutMode);
    private sealed record DesktopRunDto(Guid TaskId, string Status);
    private sealed record RunAcceptedDto(Guid TaskId, Guid? TemplateId, int? TemplateVersion, State Status, bool Synthetic,
        string MaximumUsd, string Location, bool Replayed);

    private static void Errors(RouteGroupBuilder group)
    {
        foreach (var status in new[] { 400, 401, 402, 403, 404, 409, 413, 422, 429, 500, 503 })
            group.WithMetadata(new ProducesResponseTypeMetadata(status, typeof(ErrorDto), ["application/json"]));
    }

    private static async Task<Ok<TemplateListDto>> ListAsync(HttpContext http, int? offset,
        ITemplateAdministration admin, CancellationToken ct) =>
        TypedResults.Ok(await admin.ListAsync(Owner(http), offset ?? 0, ct));

    private static async Task<Ok<TemplateDetailsDto>> ReadAsync(HttpContext http, Guid id, int? version,
        ITemplateAdministration admin, CancellationToken ct) =>
        TypedResults.Ok(await admin.ReadAsync(Owner(http), id, version, ct));

    private static async Task<Created<TemplateEditedDto>> CreateAsync(HttpContext http, EditTemplate request,
        ManageTemplates editor, CancellationToken ct)
    {
        var result = await editor.EditAsync(Owner(http), null, request, ct);
        return TypedResults.Created($"/api/request-templates/{result.Id}", result);
    }

    private static async Task<Ok<TemplateEditedDto>> EditAsync(HttpContext http, Guid id, EditTemplate request,
        ManageTemplates editor, CancellationToken ct) =>
        TypedResults.Ok(await editor.EditAsync(Owner(http), id, request, ct));

    private static async Task<Ok<TemplateChangedDto>> PublishAsync(HttpContext http, Guid id, PublishTemplate request,
        ITemplateAdministration admin, CancellationToken ct) =>
        TypedResults.Ok(await admin.ChangeAsync(Owner(http), id, request, TemplateState.Published, ct));

    private static async Task<Ok<TemplateChangedDto>> PauseAsync(HttpContext http, Guid id, PublishTemplate request,
        ITemplateAdministration admin, CancellationToken ct) =>
        TypedResults.Ok(await admin.ChangeAsync(Owner(http), id, request, TemplateState.Paused, ct));

    private static async Task<Ok<TemplateChangedDto>> ArchiveAsync(HttpContext http, Guid id, PublishTemplate request,
        ITemplateAdministration admin, CancellationToken ct) =>
        TypedResults.Ok(await admin.ChangeAsync(Owner(http), id, request, TemplateState.Archived, ct));

    private static async Task<Ok<RunActivityDto>> ActivityAsync(HttpContext http, Guid? templateId, Guid? keyId, int? offset,
        RunResults results, CancellationToken ct) =>
        TypedResults.Ok(await results.ListAsync(Owner(http), templateId, keyId, offset ?? 0, ct));

    private static async Task<Ok<ModelSignature>> InspectAsync(HttpContext http, InspectModel request,
        ModelInspector inspector, CancellationToken ct) =>
        TypedResults.Ok(await inspector.InspectAsync(Owner(http), request, ct));

    private static Ok<QuoteDto> TrainingQuote(HttpContext http, TrainingQuoteRequest request, TrainingPrices prices) =>
        TypedResults.Ok(prices.Issue(Owner(http), request));

    private static Ok<QuoteDto> PublicTrainingQuote(HttpContext http, TrainingQuoteRequest request, TrainingPrices prices) =>
        TrainingQuote(http, request.Source switch
        {
            PublicTaskRequest.Onnx => request,
            PublicTaskRequest.HuggingFace => request with { Source = "language" },
            _ => throw new AdmissionException(400, "Choose onnx or huggingface.")
        }, prices);

    private static Task<IResult> PreviewTaskAsync(HttpContext http, PublicTaskRequest request,
        LanguageTaskHandler handler, CancellationToken ct) =>
        request is PublicTaskRequest.Decoder text
            ? LanguageEndpoints.PreviewAsync(text.Request, http.User, handler, ct)
            : throw new AdmissionException(400, "The placement preview requires a Hugging Face text model.");

    private static async Task<IResult> CreateTaskAsync(HttpContext http, PublicTaskRequest request, RunContext scope,
        [FromServices] CreateTaskCommandHandler graphs, [FromServices] IValidator<CreateTaskCommand> validator,
        LanguageTaskHandler languages, ModelRuns runs, CancellationToken ct)
    {
        switch (request)
        {
            case PublicTaskRequest.Graph graph:
                return await TaskEndpoints.CreateTaskAsync(http.User, scope, graphs, validator, graph.Request, ct);
            case PublicTaskRequest.Decoder text:
                return await LanguageEndpoints.SubmitAsync(text.Request, http.User, languages, scope, ct);
            case PublicTaskRequest.Inference inference:
                var started = await runs.RunDirectAsync(Owner(http), Replay(http), inference.Request, ct);
                var ticket = started.Ticket ?? throw new KeyNotFoundException();
                return TaskEndpoints.CreatedTask(new Contracts.Models.TaskDto
                {
                    Id = ticket.TaskId, Type = Contracts.Models.TaskType.Inference, Status = ticket.Status,
                    CreatedAt = ticket.CreatedAt, EstimatedCost = ticket.Maximum, Name = inference.Request.Name
                }, scope);
            default:
                throw new AdmissionException(400, "Choose onnx or huggingface.");
        }
    }

    private static Ok<QuoteDto> Preview(QuoteRequest request, Quotes quotes) => TypedResults.Ok(quotes.Preview(request));

    private static async Task<Ok<QuoteDto>> DirectQuoteAsync(HttpContext http, ManualModelRun request,
        ModelRuns runs, CancellationToken ct) =>
        TypedResults.Ok(await runs.QuoteDirectAsync(Owner(http), request, ct));

    private static async Task<Accepted<DesktopRunDto>> DesktopRunAsync(HttpContext http, ManualModelRun request,
        ModelRuns runs, CancellationToken ct)
    {
        var run = await runs.RunDirectAsync(Owner(http), Replay(http), request, ct);
        return TypedResults.Accepted($"/api/tasks/{run.TaskId}", new DesktopRunDto(run.TaskId, run.Ticket?.Status.ToString() ?? "Pending"));
    }

    private static Ok<PriceDto> Pricing(IOptions<RateCard> rates, IOptions<StripeKeys> payments)
    {
        var card = rates.Value;
        var price = card.Tokens(1, 1, 1);
        string PerMillion(bool input) => FrozenPrice.Usd(price.Cost(input ? 1000000 : 0, input ? 0 : 1000000)
            * price.MaximumFactor);
        return TypedResults.Ok(new PriceDto(card.Version, PerMillion(true), PerMillion(false),
            FrozenPrice.Usd(card.Compute(1000, 1, 0, false, false).Maximum),
            FrozenPrice.Usd(card.Compute(1000, 1, 1, true, false).Maximum),
            payments.Value.MatchesCheckoutMode("test") ? "test" :
            payments.Value.ConnectConfigured && payments.Value.Live ? "live" : "unavailable"));
    }

    private static Ok<KeyDto> Key(RunContext run) => TypedResults.Ok(new KeyDto(run.KeyId, run.TemplatesOnly, run.Synthetic));

    private static async Task<Ok<GroupUploadDto>> UploadsAsync(HttpContext http, UploadRequest request,
        ModelInputs inputs, CancellationToken ct) =>
        TypedResults.Ok(await inputs.StageDirectAsync(Owner(http), request, ct));

    private static async Task<Ok<TemplateSignatureDto>> SignatureAsync(HttpContext http, Guid id,
        ITemplateCatalog templates, CancellationToken ct)
    {
        var template = await templates.ResolveAsync(Owner(http), id, ct);
        var definition = template.Definition;
        return TypedResults.Ok(new TemplateSignatureDto(id, template.Name, template.Version, definition.Source,
            definition.Inputs.Where(f => !f.Fixed.HasValue), definition.Outputs, definition.MaxItems));
    }

    private static async Task<Ok<InputUploadDto>> InputsAsync(HttpContext http, Guid id, InputSlot request,
        ModelInputs inputs, CancellationToken ct) =>
        TypedResults.Ok(await inputs.StageAsync(Owner(http), id, request, ct));

    private static async Task<Ok<QuoteDto>> TemplateQuoteAsync(HttpContext http, Guid id, ModelRun request,
        ModelRuns runs, CancellationToken ct) =>
        TypedResults.Ok(await runs.QuoteTemplateAsync(Owner(http), id, request, ct));

    private static async Task<Accepted<RunAcceptedDto>> TemplateRunAsync(HttpContext http, Guid id, ModelRun request,
        ModelRuns runs, CancellationToken ct) =>
        AcceptedRun(await runs.RunTemplateAsync(Owner(http), id, Replay(http), request, ct));

    private static async Task<Ok<ModelSignature>> InspectApiAsync(HttpContext http, InspectModel request,
        ModelInspector inspector, ModelInputs inputs, RunContext run, CancellationToken ct)
    {
        if (run.TemplatesOnly) throw new AdmissionException(403, "Use your template signature.");
        if (request.Source != "onnx") return await InspectAsync(http, request, inspector, ct);
        var file = await inputs.ResolveModelAsync(request.Model, ct);
        var signature = await inspector.InspectAsync(Owner(http), request with { Model = file }, ct);
        return TypedResults.Ok(signature with { Model = request.Model });
    }

    private static async Task<Accepted<RunAcceptedDto>> DirectRunAsync(HttpContext http, ManualModelRun request,
        ModelRuns runs, CancellationToken ct) =>
        AcceptedRun(await runs.RunDirectAsync(Owner(http), Replay(http), request, ct));

    private static Accepted<RunAcceptedDto> AcceptedRun(StartedRun run)
    {
        var ticket = run.Ticket ?? throw new KeyNotFoundException();
        var location = $"/v1/runs/{ticket.TaskId}";
        return TypedResults.Accepted(location, new RunAcceptedDto(ticket.TaskId, ticket.TemplateId, ticket.TemplateVersion,
            ticket.Status, ticket.Synthetic, FrozenPrice.Usd(ticket.Maximum), location, run.Replayed));
    }

    private static async Task<Ok<RunResultsDto>> ResultsAsync(HttpContext http, Guid id, int? offset,
        RunResults results, CancellationToken ct)
    {
        var run = await results.ReadAsync(Owner(http), id, offset ?? 0, ct);
        if (!run.Terminal) http.Response.Headers.RetryAfter = "3";
        return TypedResults.Ok(run);
    }

    private static async Task<Ok<CancelledRunDto>> CancelAsync(HttpContext http, Guid id,
        RunResults results, CancellationToken ct) =>
        TypedResults.Ok(await results.CancelAsync(Owner(http), id, ct));

    private static void Evidence(RouteGroupBuilder group)
    {
        group.MapGet("/{id:guid}/topology", TopologyAsync);
        group.MapGet("/{id:guid}/receipt", ReceiptAsync);
    }

    private static async Task<Results<Ok<TaskTopologyDto>, NotFound>> TopologyAsync(
        HttpContext http, Guid id, TaskEvidence evidence, CancellationToken ct) =>
        await evidence.TopologyAsync(Owner(http), id, ct) is { } topology ? TypedResults.Ok(topology) : TypedResults.NotFound();

    private static async Task<Results<Ok<TaskReceiptDto>, NotFound>> ReceiptAsync(
        HttpContext http, Guid id, TaskEvidence evidence, CancellationToken ct) =>
        await evidence.ReceiptAsync(Owner(http), id, ct) is { } receipt ? TypedResults.Ok(receipt) : TypedResults.NotFound();

    [LoggerMessage(4703, LogLevel.Information, "Starting {Operation} on trace {TraceId}")]
    private static partial void Starting(ILogger logger, string operation, string traceId);

    [LoggerMessage(4704, LogLevel.Information,
        "{Operation} on trace {TraceId} ended with {Outcome} ({StatusCode}) in {ElapsedMs} ms")]
    private static partial void Finished(ILogger logger, string operation, string traceId, string outcome,
        int? statusCode, double elapsedMs);

    private static async ValueTask<object?> TranslateAsync(EndpointFilterInvocationContext call, EndpointFilterDelegate next)
    {
        call.HttpContext.Response.Headers.CacheControl = "private, no-store";
        call.HttpContext.Response.Headers["Referrer-Policy"] = "no-referrer";
        var mutation = call.HttpContext.GetEndpoint()?.Metadata.GetMetadata<Mutation>();
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        var logger = call.HttpContext.RequestServices.GetRequiredService<ILogger<ModelRuns>>();
        var trace = System.Diagnostics.Activity.Current?.TraceId.ToString() ?? call.HttpContext.TraceIdentifier;
        if (mutation != null) Starting(logger, mutation.Operation, trace);
        int? status = null;
        try
        {
            var result = await next(call);
            status = (result as IStatusCodeHttpResult)?.StatusCode ?? call.HttpContext.Response.StatusCode;
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !call.HttpContext.RequestAborted.IsCancellationRequested)
        {
            var error = ex switch
            {
                AdmissionException e => (e.Status, e.Message),
                KeyNotFoundException => (404, "Run, key or template not found."),
                UnauthorizedAccessException => (401, "Please authenticate."),
                Language.Application.InsufficientFundsException => (402, "Insufficient balance."),
                NotSupportedException or InvalidRequest => (422, ex.Message),
                ArgumentException or InvalidDataException or OverflowException or System.Text.Json.JsonException =>
                    (422, "Invalid model, inputs, resources or limits."),
                HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound } => (422, "Model or revision not found."),
                HttpRequestException or Azure.RequestFailedException or OperationCanceledException => (503, "Model or storage unavailable."),
                _ => (500, "Could not process this request.")
            };
            status = error.Item1;
            if (status >= 500) logger.LogError(new EventId(4701, "ModelRequestFailed"),
                "Model request failed with {Type} ({StatusCode}) on trace {TraceId}", ex.GetType().Name, status, trace);
            var body = ex is ModelLoadException model
                ? new ErrorDto(error.Item2,
                    System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(model.Failure.ToString()), model.Alternatives)
                : new ErrorDto(error.Item2);
            return TypedResults.Json(body, statusCode: error.Item1);
        }
        finally
        {
            if (mutation != null)
            {
                var outcome = status switch { null => "Cancelled", >= 500 => "Failed", >= 400 => "Rejected", _ => "Succeeded" };
                Finished(logger, mutation.Operation, trace, outcome, status,
                    System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
        }
    }
}
