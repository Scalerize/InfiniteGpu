using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Shared.Services;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal sealed record InspectModel(string Model, string? Revision = null, string? Pipeline = null,
    string? Source = null, ModelField[]? Inputs = null, ModelField[]? Outputs = null);

internal interface IModelCatalogReader
{
    Task<PipelineBundle> ReadAsync(string model, string? revision, CancellationToken ct);
    Task<bool> SupportsNativeAsync(PipelineBundle bundle, CancellationToken ct);
}

internal sealed class ModelInspector(IModelCatalogReader catalog, ITaskResourceEstimator resources,
    Microsoft.Extensions.Options.IOptions<PipelineLimits> options,
    Microsoft.Extensions.Options.IOptions<Language.Domain.LanguageOptions> language)
{
    internal async Task<ModelSignature> InspectAsync(string owner, InspectModel request, CancellationToken ct)
    {
        if (request.Source == "onnx")
        {
            if (!ArtifactReference.TryParse(request.Model, out var address) || address.FileType != TaskUploadFileType.Model ||
                address.InputName != "model" || !address.FileExtension.Equals("onnx", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Upload an ONNX file first.");
            // The desktop's bounded protobuf reader extracts tensor types, shape and dynamic axes locally.
            // Verify ownership and existence here without loading large model graphs into the API process.
            await resources.EstimateAsync(owner, TaskType.Inference, [request.Model], null, ct);
            var signature = new ModelSignature("onnx", request.Model, request.Inputs ?? [], request.Outputs ?? [],
                Runtime: "onnx", Distributed: true);
            ValidateFields(signature.Inputs, signature.Outputs);
            return signature;
        }
        if (request.Source is not (null or "huggingface" or "language" or "pipeline") ||
            !HubRevision.ValidName(request.Model) || request.Revision != null && !HubRevision.ValidCommit(request.Revision) ||
            request.Pipeline?.Length > 80) throw new ArgumentException("Use owner/model and an optional full commit.");
        var bundle = await catalog.ReadAsync(request.Model, request.Revision, ct);
        var task = (request.Pipeline ?? bundle.Tag) switch
        {
            "text-to-speech" => "text-to-audio",
            "vqa" => "visual-question-answering",
            "ner" => "token-classification",
            "sentiment-analysis" => "text-classification",
            "audio-classification" when bundle.Architecture == "clap" => "zero-shot-audio-classification",
            "image-to-text" or "image-text-to-text" => "image-text-to-text",
            "translation" or "summarization" => "text2text-generation",
            var other => other
        };
        bool distributed = task == "text-generation" && bundle.Architecture is "llama" or "qwen2" &&
            request.Source != "pipeline" && await catalog.SupportsNativeAsync(bundle, ct);
        if (!distributed && !PipelineCatalog.Supports(task, bundle.Architecture))
            throw new NotSupportedException("The selected task and architecture have no compatible built-in adapter.");
        ModelField text = new("text", "text");
        ModelField prompt = new("prompt", "text");
        ModelField image = new("image", "image", "png,jpg,jpeg,webp");
        ModelField audio = new("audio", "audio", "wav");
        ModelField labels = new("labels", "json");
        ModelField question = new("question", "text");
        ModelField json = new("result", "json");
        (ModelField[] inputs, ModelField output) mapping = task switch
        {
            "text-generation" => ([prompt], text),
            "text2text-generation" => ([text], text),
            "automatic-speech-recognition" => ([audio], text),
            "audio-classification" => ([audio], json),
            "zero-shot-audio-classification" => ([audio, labels], json),
            "text-to-audio" => ([text], new ModelField("audio", "audio", "wav")),
            "image-text-to-text" => ([image with { Optional = bundle.Architecture.StartsWith("qwen", StringComparison.Ordinal) },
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
            _ => ([text], json)
        };
        return new ModelSignature(distributed ? "language" : "pipeline", bundle.Repository,
            mapping.inputs.Select(field => distributed
                ? field with { MaxBytes = language.Value.MaxPromptBytes }
                : options.Value.Apply(task, field)).ToArray(), [mapping.output],
            bundle.Revision, task, bundle.Bytes, bundle.License, bundle.Architecture,
            distributed ? "native" : PipelineBundle.Runtime, distributed);
    }

    internal static void ValidateFields(ModelField[]? inputs, ModelField[]? outputs)
    {
        foreach (var list in new[] { inputs, outputs })
            if (list is not { Length: > 0 and <= 128 } || list.Any(f => f == null ||
                f.Name is not { Length: > 0 and <= 256 } || string.IsNullOrWhiteSpace(f.Name) || f.Name.Any(char.IsControl) ||
                f.Kind is not ("json" or "text" or "binary" or "audio" or "image") ||
                f.Format?.Length > 50 || f.Format?.Any(char.IsControl) == true || f.DataType?.Length > 50 ||
                f.Shape?.Length > 16 || f.Shape?.Any(d => d < -1) == true || f.MaxBytes is < 1 or > int.MaxValue) ||
                list.Select(f => f.Name).Distinct(StringComparer.Ordinal).Count() != list.Length)
                throw new AdmissionException(422, "Each model field needs a unique name and a valid type.");
    }
}
