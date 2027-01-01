using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Language.Domain;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record InspectModel(string Model, string? Revision = null, string? Pipeline = null,
    string? Source = null, ModelField[]? Inputs = null, ModelField[]? Outputs = null, bool Studio = false,
    IReadOnlyDictionary<string, string>? ComponentPins = null, PipelineAdapter? Adapter = null);

internal interface IModelCatalogReader
{
    Task<PipelineBundle> ReadAsync(string model, string? revision, CancellationToken ct);
    Task<PipelineAdapter> PinAdapterAsync(PipelineAdapter adapter, CancellationToken ct) =>
        throw new NotSupportedException("Choose a base model and its full commit hash.");
    async Task<PipelineBundle> ReadSelectedAsync(string model, string? revision,
        IReadOnlyDictionary<string, string>? pins, CancellationToken ct, PipelineAdapter? adapter = null)
    {
        var bundle = await ReadAsync(model, revision, ct);
        ComponentSelection.Check(pins, bundle.ComponentPins, adapter, bundle.Adapter);
        return bundle;
    }
}

internal sealed record PipelineSelection(ModelSignature Signature, PipelineBundle Bundle)
{
    internal HubRevision? TextDecoder => Signature.Pipeline == "text-generation" &&
        Bundle.Supports("text-generation") && Signature.Inputs is [{ Name: "prompt", Kind: "text" }] &&
        Signature.Outputs is [{ Name: "text", Kind: "text" }] ? Bundle.Decoder : null;
}

internal sealed class ModelInspector(IModelCatalogReader catalog, ITaskResourceEstimator resources,
    Microsoft.Extensions.Options.IOptions<PipelineLimits> options,
    Microsoft.Extensions.Options.IOptions<Language.Domain.LanguageOptions> language, IPipelineCapacityReader capacity,
    RunContext scope, Language.Application.LanguageTaskHandler languages, IActivationLinkBudget links)
{
    internal async Task<PipelineSelection> SelectAsync(TemplateDefinition definition, BoundInputs inputs, CancellationToken ct)
    {
        var request = new InspectModel(definition.Model, definition.Revision, definition.Pipeline, "pipeline",
            ComponentPins: definition.ComponentPins, Adapter: definition.Adapter);
        var bundle = await InspectCheckpointAsync(request, ct);
        if (scope is { TemplateId: not null } && definition.Pipeline is { } stored && definition.Revision is { } pin)
            bundle = bundle.ForSavedOperation(stored, pin);
        var signature = Describe(request, bundle);
        if (bundle.Supports("text-generation")) signature = ForInputs(signature, inputs);
        return new(signature, bundle.ForOperation(signature.Pipeline!));
    }

    internal async Task<PipelineSchedule> PlanAsync(string owner, Guid task, TemplateDefinition definition, PipelineSelection model,
        BoundInputs inputs, Func<PipelineRuntimeLimits, PipelineRates> estimateRates, CancellationToken ct)
    {
        var (signature, bundle) = model;
        definition = definition with { Pipeline = signature.Pipeline };
        var selected = bundle.ForTask(signature.Pipeline ?? bundle.Tag, definition.MaxNewTokens);
        var (policy, budget) = MediaPlanning.Prepare(definition, selected, inputs, options.Value);
        var rates = estimateRates(policy);
        var snapshot = await capacity.ReadAsync(owner, scope.Target, rates.Standard, bundle.CacheKey, ct,
            selected.RequiresComponentRuntime);
        var plan = await PlaceAsync(owner, task, definition, inputs, selected, policy, budget, snapshot, rates, scope.Target, ct);
        if (budget == null || plan.Deferred is not { } deferred) return plan;
        var media = new DeferredMedia(definition.ContextTokens, definition.WorkerCount, definition.Precision,
            definition.Partitioning, inputs.Waves);
        return plan with { Deferred = deferred with { Media = media } };
    }

    internal Task<PipelineSchedule> RefitMediaAsync(string owner, Guid task, RunTarget target,
        WaitingPipelineSpec original, PipelineBundle checkpoint, BoundInputs inputs, PipelineCapacity snapshot,
        decimal hourly, CancellationToken ct)
    {
        var job = original.Pipeline;
        var saved = original.DeferredPipeline;
        var media = saved.Media ?? throw new InvalidDataException("Missing deferred media options.");
        var definition = new TemplateDefinition("pipeline", job.Model, job.Inputs, job.Outputs, job.Revision,
            job.Pipeline, job.MaxNewTokens, media.ContextTokens, media.WorkerCount, media.Precision,
            Partitioning: media.Partitioning, Target: target);
        var selected = checkpoint.ForTask(job.Pipeline, job.MaxNewTokens);
        var budget = MediaPlanning.Budget(definition, inputs, selected, saved.Policy);
        return PlaceAsync(owner, task, definition, inputs, selected, saved.Policy, budget, snapshot,
            new(hourly, hourly), target, ct);
    }

    private async Task<PipelineSchedule> PlaceAsync(string owner, Guid task, TemplateDefinition definition,
        BoundInputs inputs, PipelineBundle selected, PipelineLimits policy, MediaBudget? budget, PipelineCapacity snapshot,
        PipelineRates rates, RunTarget target, CancellationToken ct)
    {
        bool tools = scope?.ToolPolicyJson != null;
        if (tools) budget = MediaPlanning.ToolBudget(definition, inputs, budget);
        Func<decimal, long, MediaDecoder?>? placeMedia = null;
        return await snapshot.PlanAsync(rates, Place,
            definition.Partitioning is { Enabled: true } partition ? partition.Guidance : GuidancePreference.Serial);

        async Task<PipelineSchedule> Place(PipelineDevice[] offers, decimal hourly, long ceiling)
        {
            ct.ThrowIfCancellationRequested();
            // A language-only PC cannot run the encoder or codec. Keep the whole
            // chain provisional until the first pipeline worker is available.
            if (tools && offers.Length == 0)
                throw new AdmissionException(503, "No media encoder is available for this tool request.");
            if (budget == null || offers.Length == 0)
                return PipelineSchedule.Create(definition, inputs, selected, policy, offers);
            // A single resident stage avoids a media upload and an additional process launch.
            PipelineSchedule? local = null;
            if (!tools && definition.WorkerCount <= 1 && definition.Partitioning is not { Enabled: true, RequestedStageCount: > 1 })
            {
                try
                {
                    local = PipelineSchedule.Create(definition, inputs, selected, policy, offers);
                    if (local.Stages is [{ StreamFromBytes: 0 }]) return local;
                }
                catch (AdmissionException error) when (error.Status is 422 or 503)
                {
                    // The text loop may fit across a cohort even if no device can hold its complete state.
                }
            }
            placeMedia ??= await languages.PrepareMediaAsync(task, owner, rates.Standard, budget, ct, target);
            var decoder = placeMedia(hourly, ceiling);
            if (decoder != null)
            {
                try
                {
                    var plan = PipelineSchedule.Create(definition, inputs, selected, policy, offers, decoder);
                    if (MediaPlanning.FitsControl(decoder, inputs, plan.MaxWindows, links)) return plan;
                    if (tools) throw new AdmissionException(422, "Reduce the tool selection, prompt or result size.");
                }
                catch (AdmissionException error) when (!tools && error.Status is 422 or 503)
                {
                    // An additional encoder cut can exceed a configured stage or activation budget.
                }
            }
            if (tools) throw new AdmissionException(503, "No compatible language decoder is available for this tool request.");
            return local ?? PipelineSchedule.Create(definition, inputs, selected, policy, offers);
        }
    }

    internal async Task<ModelSignature> InspectAsync(string owner, InspectModel request, CancellationToken ct)
    {
        if (request.Source == "onnx")
        {
            if (request.Adapter != null || request.ComponentPins != null ||
                !ArtifactReference.TryParse(request.Model, out var address) || address.FileType != TaskUploadFileType.Model ||
                address.InputName != "model" || !address.FileExtension.Equals("onnx", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Upload an ONNX file first.");
            // The desktop's bounded protobuf reader extracts tensor types, shape and dynamic axes locally.
            // Verify ownership and existence here without loading large model graphs into the API process.
            await resources.EstimateAsync(owner, TaskType.Inference, [request.Model], null, ct);
            var signature = new ModelSignature("onnx", request.Model, request.Inputs ?? [], request.Outputs ?? [],
                Runtime: "onnx", Distributed: true);
            ValidateFields(signature.Inputs, signature.Outputs, onnx: true);
            return signature;
        }
        var bundle = await InspectCheckpointAsync(request, ct, allowPin: true);
        var selected = Describe(request, bundle);
        if (bundle.Program is not { Tasks.Length: > 1 } program) return selected;
        var choices = new List<ModelOperation>(program.Tasks.Length);
        foreach (string task in program.Tasks.Distinct(StringComparer.Ordinal))
        {
            if (task == "automatic-speech-recognition" && bundle.Network?.Waveform?.MissingCtcVocabulary == true)
                continue;
            var signature = task == selected.Pipeline ? selected : Describe(request with { Pipeline = task }, bundle);
            choices.Add(new(signature.Source, signature.Pipeline!, signature.Inputs, signature.Outputs,
                signature.Runtime!, signature.Distributed) { SupportsGuidancePair = signature.SupportsGuidancePair,
                    SupportsTools = signature.SupportsTools });
        }
        return choices.Count > 1 ? selected with { Operations = choices.ToArray() } : selected;
    }

    private async Task<PipelineBundle> InspectCheckpointAsync(InspectModel request, CancellationToken ct, bool allowPin = false)
    {
        if (request.Source is not (null or "huggingface" or "language" or "pipeline") ||
            !HubLocation.Valid(request.Model) || request.Revision != null && !HubRevision.ValidCommit(request.Revision) ||
            request.Pipeline?.Length > 80) throw new ArgumentException("Use owner/model and an optional full commit.");
        var adapter = request.Adapter;
        if (adapter != null)
        {
            if (!adapter.CanInspect() || request.Revision == null || request.Source == "language" ||
                !adapter.IsValid() && !allowPin)
                throw new AdmissionException(422, "Choose a pinned model, a complete base and a valid adapter coefficient.");
            if (!adapter.IsValid())
            {
                // A dependency prompt can be answered much later. Never resolve a newer
                // base at that point, even when the original selector had no revision.
                adapter = request.ComponentPins == null ? await catalog.PinAdapterAsync(adapter, ct)
                    : adapter.AtRevision(request.ComponentPins.GetValueOrDefault(adapter.Basis))
                        ?? throw new AdmissionException(422, "Choose components for the same base model revision.");
            }
        }
        return await catalog.ReadSelectedAsync(request.Model, request.Revision, request.ComponentPins, ct, adapter);
    }

    private ModelSignature Describe(InspectModel request, PipelineBundle bundle)
    {
        if (request.Studio && (string.Equals(bundle.Tag, "any-to-any", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(request.Pipeline?.Trim(), "any-to-any", StringComparison.OrdinalIgnoreCase)))
            throw new AdmissionException(422, "Any-to-Any models are unavailable in Studio.");
        var task = (request.Pipeline ?? bundle.Tag) switch
        {
            "text-to-speech" => "text-to-audio",
            "video-to-text" => "video-text-to-text",
            "video-classification" when bundle.Supports("zero-shot-video-classification") && !bundle.Supports("video-classification") => "zero-shot-video-classification",
            "vqa" => "visual-question-answering",
            "ner" => "token-classification",
            "sentiment-analysis" => "text-classification",
            "audio-classification" when bundle.Supports("zero-shot-audio-classification") && !bundle.Supports("audio-classification") => "zero-shot-audio-classification",
            "image-to-text" when !bundle.Supports("image-to-text") && bundle.Supports("image-text-to-text") => "image-text-to-text",
            "translation" or "summarization" => "text2text-generation",
            var other => other
        };
        if (request.Pipeline == null && !bundle.Supports(task) && bundle.Program is { Tasks.Length: > 0 } verified)
            task = verified.Tasks[0];
        bool distributed = task == "text-generation" && bundle.Decoder != null;
        if (!bundle.Supports(task))
            throw new NotSupportedException(task switch
            {
                "automatic-speech-recognition" when bundle.Network?.Waveform?.MissingCtcVocabulary == true =>
                    Compute.Models.CtcVocabulary.Missing,
                "automatic-speech-recognition" when bundle.Network is { SpeechEncoder.Decoder: true } or
                    { Acoustic.Decoder: true } or { Zipformer.Vocabulary: > 0 } => Compute.Models.TensorProgram.MissingTokenizer,
                "zero-shot-classification" when bundle.Supports("text-classification") =>
                    Compute.Models.TensorProgram.MissingLabelRoles,
                "fill-mask" => Compute.Models.TensorProgram.MissingMask,
                _ => Compute.Models.TensorProgram.WrongTask
            });
        ModelField text = new("text", "text");
        ModelField prompt = new("prompt", "text");
        ModelField image = new("image", "image", "png,jpg,jpeg,webp");
        ModelField audio = new("audio", "audio", "wav,flac");
        ModelField video = new("video", "binary", "mp4,webm,mov,mkv,avi");
        ModelField labels = new("labels", "json");
        ModelField question = new("question", "text");
        ModelField json = new("result", "json");
        (ModelField[] inputs, ModelField output) mapping = task switch
        {
            "text-generation" => ([prompt], text),
            "text-to-image" => ([prompt], new ModelField("image", "image", "png")),
            "image-to-3d" => ([image], new ModelField("geometry", "binary", "ply")),
            "image-to-image" => ([image, prompt], new ModelField("image", "image", "png")),
            "text-to-video" => ([prompt], new ModelField("video", "binary", "mp4")),
            "image-to-video" when bundle.Supports("text-to-video") =>
                ([image, prompt with { Optional = true }], new ModelField("video", "binary", "mp4")),
            "image-to-video" => ([image], new ModelField("video", "binary", "mp4")),
            "text2text-generation" => ([text], text),
            "audio-text-to-text" => ([audio, prompt], text),
            "automatic-speech-recognition" when bundle.Network?.Hybrid != null =>
                ([audio, prompt with { Optional = true }], text),
            "automatic-speech-recognition" when bundle.Network?.SpeechLanguages is { Length: > 1 } =>
                ([audio, new ModelField("language", "text", Optional: true)], text),
            "automatic-speech-recognition" => ([audio], text),
            "audio-classification" or "audio-feature-extraction" => ([audio], json),
            "video-text-to-text" => ([video, prompt with { Optional = true }], text),
            "video-classification" or "video-feature-extraction" => ([video], json),
            "zero-shot-video-classification" => ([video, labels], json),
            "zero-shot-audio-classification" => ([audio, labels], json),
            "text-to-audio" => ([text], new ModelField("audio", "audio", "wav")),
            "image-to-text" => ([image], text),
            "image-text-to-text" => ([image with { Optional = bundle.Network?.Hybrid == null && bundle.Supports("text-generation") },
                prompt with { Optional = true }], text),
            "image-classification" or "image-feature-extraction" or "object-detection" => ([image], json),
            "image-segmentation" or "depth-estimation" => ([image], new ModelField("image", "image", "png")),
            "question-answering" => ([question, text with { Name = "context" }], json),
            "visual-question-answering" => ([image, question], json),
            "document-question-answering" => ([image with { Optional = bundle.Architecture == "layoutlm" },
                question, new ModelField("word_boxes", "json")], json),
            "zero-shot-image-classification" or "zero-shot-object-detection" => ([image, labels], json),
            "zero-shot-classification" => ([text, labels], json),
            "sentence-similarity" => ([text, text with { Name = "other" }], json),
            "text-classification" or "token-classification" or "feature-extraction" or "fill-mask" => ([text], json),
            _ => throw new NotSupportedException(Compute.Models.TensorProgram.WrongTask)
        };
        return new ModelSignature(distributed ? "language" : "pipeline", bundle.Repository,
            mapping.inputs.Select(field => distributed
                ? field with { MaxBytes = language.Value.MaxPromptBytes }
                : options.Value.Apply(task, field)).ToArray(), [mapping.output],
            bundle.Revision, task, bundle.Bytes, bundle.License, bundle.Architecture,
            distributed ? "native" : bundle.ForOperation(task).RequiredRuntime, distributed || bundle.Layout is { Blocks.Length: > 1 })
        {
            SupportsGuidancePair = bundle.RequiresComponentRuntime && bundle.Layout?.Diffusion?.SupportsPairedGuidance(task) == true,
            SupportsTools = bundle.Adapter == null && mapping.output is { Name: "text", Kind: "text" } &&
                mapping.inputs.Any(input => input is { Name: "prompt", Kind: "text" }) &&
                (task == "text-generation" ? distributed : bundle.Decoder?.Config.Axes != null &&
                    bundle.Network?.GridPrompt is { VideoDelimiters: null }) &&
                AllowsTools(bundle.Repository, bundle.Revision, task),
            Adapter = bundle.Adapter,
            ComponentPins = bundle.ComponentPins.Count > 0 ? bundle.ComponentPins : null
        };
    }

    internal bool AllowsTools(string model, string? revision, string? operation) =>
        language.Value.EnableTools && OpenAI.Domain.ToolProtocol.Supports(model, revision, operation);

    // Resolve the operation from the entire bound batch. Keep the public signature,
    // revision and outputs, and never elide a required field or a supplied modality.
    internal static ModelSignature ForInputs(ModelSignature signature, BoundInputs inputs)
    {
        if (inputs.Items.Length == 0 || signature.Outputs is not [{ Name: "text", Kind: "text" }] ||
            signature.Inputs.Any(f => f.Name != "prompt" && !f.Optional) ||
            signature.Inputs.FirstOrDefault(f => f is { Name: "prompt", Kind: "text" }) is not { } prompt ||
            inputs.Items.Any(row => row.Count != 1 || !row.TryGetValue("prompt", out var value) ||
                value.ValueKind != System.Text.Json.JsonValueKind.String))
            return signature;
        return signature with { Pipeline = "text-generation", Inputs = [prompt with { Optional = false }] };
    }

    internal static void ValidateFields(ModelField[]? inputs, ModelField[]? outputs, bool onnx = false)
    {
        foreach (var list in new[] { inputs, outputs })
            if (list is not { Length: > 0 and <= 128 } || list.Any(f => f == null ||
                f.Name is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(f.Name) || f.Name.Any(char.IsControl) ||
                f.Kind is not ("json" or "text" or "binary" or "audio" or "image") ||
                f.EncodedImage && (!onnx || list == outputs || f.Kind is not ("binary" or "json") ||
                    !OnnxImageInput.IsVector(f.DataType, f.Shape) ||
                    f.Format is { Length: > 0 and <= 50 } formats &&
                        formats.Split(',').Any(extension => !OnnxImageInput.IsAccepted(extension.ToLowerInvariant()))) ||
                f.Format?.Length > 50 || f.Format?.Any(char.IsControl) == true || f.DataType?.Length > 50 ||
                f.Shape?.Length > 16 || f.Shape?.Any(d => d < -1) == true || f.MaxBytes is < 1 or > int.MaxValue) ||
                list.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != list.Length)
                throw new AdmissionException(422, "Each model field needs a unique name and a valid type.");
        if (onnx && (inputs!.Any(f => !TensorPorts.CanDescribe(f.DataType)) ||
                     outputs!.Any(f => !TensorPorts.CanDescribe(f.DataType))))
            throw new AdmissionException(422, TensorPorts.Guidance);
    }
}
