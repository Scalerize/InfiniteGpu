using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Features.Language.Domain;

namespace InfiniteGPU.Backend.Features.Templates.Application;

/// <summary>Bind the same native request for a text model and for a text-only invocation
/// of a multimodal model. A mixed lot must keep its encoder and the original row order.</summary>
internal sealed record DecoderSubmission(LanguageTaskRequest Command, PipelineDecoder? Pipeline)
{
    internal static DecoderSubmission? Create(Guid id, string name, TemplateDefinition definition, BoundInputs inputs,
        PipelineSelection? selection, LanguageOptions limits)
    {
        var decoder = selection?.TextDecoder;
        var rows = inputs.Items;
        if (selection != null && (decoder == null || rows.Length == 0 || rows.Length > limits.MaxInferenceSequences ||
            (long)rows.Length * definition.MaxNewTokens > limits.MaxNewTokens ||
            definition.ContextTokens > Math.Min(limits.MaxContext, decoder.Config.MaxPositionEmbeddings) ||
            definition.Precision == "bfloat16" && !DecoderWorkload.NativeBfloat16(decoder.Config)))
            return null;

        var prompts = new string[rows.Length];
        int bytes = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            string text = rows[i]["prompt"].GetString()!;
            if (selection != null && string.IsNullOrWhiteSpace(text)) return null;
            prompts[i] = rows.Length == 1 ? text : JsonSerializer.Serialize(text);
            if (selection == null) continue;
            bytes = checked(bytes + Encoding.UTF8.GetByteCount(prompts[i]) + (i > 0 ? 1 : 0));
            if (bytes > limits.MaxPromptBytes) return null;
        }
        var command = new LanguageTaskRequest
        {
            TaskId = id, Name = name, Model = decoder?.Repository ?? definition.Model,
            Revision = decoder?.Commit ?? definition.Revision, WorkerCount = selection == null ? definition.WorkerCount : 0,
            Precision = definition.Precision, ContextTokens = definition.ContextTokens,
            JsonLines = rows.Length > 1, MaxNewTokens = definition.MaxNewTokens,
            Prompt = rows.Length == 1 ? prompts[0] : string.Join('\n', prompts)
        };
        if (decoder == null) return new(command, null);

        var options = definition.Partitioning is { Enabled: true } p ? p : null;
        int stages = options is { RequestedStageCount: > 0 } ? options.RequestedStageCount : definition.WorkerCount;
        long memory = options?.TargetStageMemoryBytes ?? 0;
        var preference = stages > 0 || memory > 0 ? new DecoderPreference(stages, memory) : null;
        return new(command, new(decoder, rows.Sum(r => ModelRuns.PromptLimit(r)), preference));
    }
}
