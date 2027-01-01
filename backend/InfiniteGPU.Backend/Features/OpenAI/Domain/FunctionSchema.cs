using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.OpenAI.Domain;

internal static class FunctionSchema
{
    internal const int ArgumentBytes = ToolSchema.ArgumentBytes;

    internal static void Validate(JsonElement schema)
    {
        try { ToolSchema.Validate(schema); }
        catch (ArgumentException error) { throw CompletionError.Invalid("tools", error.Message); }
    }

    internal static bool Matches(JsonElement schema, JsonElement value) => ToolSchema.Matches(schema, value);
}
