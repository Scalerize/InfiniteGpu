using System.Text;
using System.Text.Json;
using InfiniteGPU.Backend.Features.OpenAI.Domain;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Templates.Domain;

namespace InfiniteGPU.Backend.Features.Templates.Application;

// The caller supplies results only. The previous assistant calls are read from the
// settled leader task, never from a browser event or a caller-provided transcript.
internal static class ToolConversation
{
    private sealed record Context(string Binding, ChatTurn[] Messages);

    internal static void Validate(ToolPolicy policy)
    {
        if (policy.Version != ToolProtocol.Version)
            throw new AdmissionException(422, "Unsupported tool policy version.");
        try { ToolProtocol.Validate(policy.Tools, policy.Choice, policy.Parallel); }
        catch (CompletionError error) { throw new AdmissionException(422, error.Message); }
    }

    internal static async Task<ModelRun> PrepareAsync(string owner, Guid id, TemplateDefinition definition,
        ModelRun run, RunContext scope, ITemplateCatalog templates, RunResults results, CancellationToken ct)
    {
        var pipeline = definition.Pipeline;
        if (pipeline == "image-text-to-text" && definition.Inputs.Any(f => f is { Name: "image", Optional: true, Fixed: null }) &&
            run.Inputs?.ContainsKey("image") == false)
            pipeline = "text-generation";
        if (definition.ToolPolicy is not { } policy ||
            !ToolProtocol.Supports(definition.Model, definition.Revision, pipeline) ||
            definition.Outputs is not [{ Name: "text", Kind: "text" }] || definition.Source is not ("language" or "pipeline"))
            throw new AdmissionException(422, "Tools are unavailable for this model or version.");
        Validate(policy);
        if (run.EnabledTools is { } names)
        {
            if (names.Length > policy.Tools.Length) throw new AdmissionException(422, "Invalid tool selection.");
            var selection = policy.Tools.Where(t => names.Contains(t.Function.Name, StringComparer.Ordinal)).ToArray();
            if (selection.Length != names.Length) throw new AdmissionException(422, "Select only distinct published tools.");
            if (selection.Length == 0)
            {
                if (run.ToolResponse != null || policy.Choice is not ("auto" or "none"))
                    throw new AdmissionException(422, "A tool is required for this request.");
                return run;
            }
            policy = policy with { Tools = selection };
            Validate(policy);
        }
        if (run.Items != null || run.Inputs == null || !run.Inputs.TryGetValue("prompt", out var prompt) ||
            prompt.ValueKind != JsonValueKind.String)
            throw new AdmissionException(422, "Supply a single text prompt for tools.");
        var binding = RequestIdentity.Hash(new { definition, run.Inputs, policy, scope.TemplateId, scope.Version, scope.KeyId, scope.UploadGroup,
            scope.StudioTurn?.ConversationId, scope.StudioTurn?.RequestId });
        var messages = new List<ChatTurn>(scope.StudioMessages ?? [new("user", prompt)]);
        scope.ToolRootId = id;
        if (run.ToolResponse is { } response)
        {
            var parent = await templates.ContinuationAsync(owner, response.TaskId, ct);
            if (parent.ToolContextJson == null || parent.ToolRootId == null ||
                parent.TemplateId != scope.TemplateId || parent.TemplateVersion != scope.Version)
                throw InvalidParent();
            var state = JsonSerializer.Deserialize<Context>(parent.ToolContextJson, JsonSerializerOptions.Web)!;
            if (binding != state.Binding) throw InvalidParent();
            var result = await results.ReadAsync(owner, parent, 0, ct);
            if (result.ToolCalls is not { Length: > 0 } calls || response.Results == null ||
                calls.Length != response.Results.Length) throw InvalidParent();
            messages.Clear();
            messages.AddRange(state.Messages);
            messages.Add(new("assistant", JsonSerializer.SerializeToElement<string?>(null), calls));
            foreach (var call in calls)
            {
                var match = Array.Find(response.Results, r => r?.ToolCallId == call.Id);
                if (match?.Content == null || Encoding.UTF8.GetByteCount(match.Content) > 32768)
                    throw new AdmissionException(422, "Supply one bounded result for each requested tool.");
                messages.Add(new("tool", JsonSerializer.SerializeToElement(match.Content), null, call.Id));
            }
            scope.ToolRootId = parent.ToolRootId;
            scope.PreviousToolTaskId = parent.TaskId;
        }
        var byteLimit = definition.Inputs.First(f => f.Name == "prompt").MaxBytes ?? 32768;
        while (true)
        {
            if (messages.Count <= 256)
            {
                var snapshot = messages.ToArray();
                string rendered;
                try { rendered = ToolProtocol.Render(definition.Model, definition.Revision, snapshot, policy.Tools, policy.Choice, policy.Parallel, pipeline); }
                catch (CompletionError error) { throw new AdmissionException(422, error.Message); }
                if (Encoding.UTF8.GetByteCount(rendered) <= byteLimit)
                {
                    scope.ToolContextJson = JsonSerializer.Serialize(new Context(binding, snapshot), JsonSerializerOptions.Web);
                    var stored = policy with { Version = ToolProtocol.OutputVersion(definition.Model, definition.Revision, pipeline) };
                    scope.ToolPolicyJson = JsonSerializer.Serialize(stored, JsonSerializerOptions.Web);
                    return run with { Inputs = new(run.Inputs, StringComparer.Ordinal)
                        { ["prompt"] = JsonSerializer.SerializeToElement(rendered) } };
                }
            }
            // Discard whole historical exchanges, then whole old call/result groups.
            // Neither the user prompt nor the last result group may be cut in half.
            if (messages.Count > 2 && messages[2].Role == "user") messages.RemoveRange(0, 2);
            else if (messages.Count > 2 && messages[1].ToolCalls is { Length: var count } && messages.Count > 2 + count)
                messages.RemoveRange(1, count + 1);
            else throw new AdmissionException(422, "Reduce the tool selection, prompt or result size.");
            if (scope.StudioTurn != null) scope.StudioTurn.ContextTrimmed = true;
        }

        static AdmissionException InvalidParent() => new(409, "Check the preceding task, inputs, selected functions and tool results.");
    }
}
