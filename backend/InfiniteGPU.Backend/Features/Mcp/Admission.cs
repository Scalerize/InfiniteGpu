using System.Text.Json;

namespace InfiniteGPU.Mcp;

internal sealed record Submission(string Path, JsonElement? Body, string? Replay);
internal sealed class InvalidArguments : Exception;

internal static class Admission
{
    internal static Submission Parse(Operation op, JsonElement args)
    {
        Validate(args, Catalog.Tools[op].InputSchema);
        var path = op.Route;
        if (op.Model)
        {
            string model = Read(args, "model");
            if (model.Length > 256 || model.Split('/') is not [var owner, var name] ||
                owner is "" or "." or ".." || name is "" or "." or ".." ||
                model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.' or '/'))) throw new InvalidArguments();
            path = path.Replace("{**model}", Uri.EscapeDataString(model), StringComparison.Ordinal);
        }
        if (op.HasId)
        {
            string id = Read(args, "id");
            if (op.Completion)
            {
                string prefix = op.Chat ? "chatcmpl-" : "cmpl-";
                if (!id.StartsWith(prefix, StringComparison.Ordinal) || id.Length != prefix.Length + 32 ||
                    !Guid.TryParseExact(id.AsSpan(prefix.Length), "N", out _)) throw new InvalidArguments();
                path = path.Replace("{id}", id, StringComparison.Ordinal);
            }
            else path = path.Replace("{id:guid}", Uuid(id).ToString("D"), StringComparison.Ordinal);
        }
        if (args.TryGetProperty("offset", out var value))
        {
            if (!value.TryGetInt32(out int offset) || offset is < 0 or > 100000) throw new InvalidArguments();
            path += FormattableString.Invariant($"?offset={offset}");
        }
        if (op.Input == Input.None) return new(path, null, null);

        var body = args.GetProperty("body");
        if (op.Effect != Effect.Run) return new(path, body, null);
        string? replay = null;
        bool native = op.Input == Input.Task && !body.TryGetProperty("run", out _);
        if (!native)
        {
            replay = Read(args, "idempotencyKey");
            if (replay.Length is 0 or > 128 || replay.Any(c => c is < '!' or > '~' or ',')) throw new InvalidArguments();
            var run = op.Input is Input.Task or Input.Direct ? body.GetProperty("run") : body;
            if (op.Input == Input.Task && (!body.TryGetProperty("definition", out _) ||
                body.TryGetProperty("taskId", out _) || Read(body, "type") != "Inference")) throw new InvalidArguments();
            Budget(run, "max_cost_usd", op.Input == Input.Run);
        }
        else
        {
            if (args.TryGetProperty("idempotencyKey", out _) || body.TryGetProperty("definition", out _))
                throw new InvalidArguments();
            _ = Uuid(Read(body, "taskId"));
            if (Read(body, "type") == "Train")
            {
                var training = Read(body, "source") == "onnx" ? body.GetProperty("training") : body;
                if (string.IsNullOrWhiteSpace(Read(training, "quoteId")) ||
                    training.GetProperty("maxTrainingSteps").GetInt32() < 1) throw new InvalidArguments();
                Budget(training, "maxCostUsd", false);
            }
            else
            {
                // Legacy graph and decoder inference have no per-call USD field.
                // Never accept a ceiling that the API would silently ignore.
                throw new ApiFailure(403);
            }
        }
        return new(path, body, replay);
    }

    private static void Budget(JsonElement body, string field, bool zeroAllowed)
    {
        if (!body.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDecimal(out decimal budget) || budget < 0 || !zeroAllowed && budget == 0)
            throw new InvalidArguments();
    }

    private static Guid Uuid(string id) =>
        id.Length == 36 && Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty ? value : throw new InvalidArguments();

    private static string Read(JsonElement body, string name) =>
        body.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()! : throw new InvalidArguments();

    // Validate the closed transport shapes before passing model-specific fields to the API's own validators.
    private static void Validate(JsonElement value, JsonElement schema)
    {
        if (schema.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
            !(type.GetString() switch
            {
                "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
                "number" => value.ValueKind == JsonValueKind.Number,
                "object" => value.ValueKind == JsonValueKind.Object,
                "array" => value.ValueKind == JsonValueKind.Array,
                "string" => value.ValueKind == JsonValueKind.String,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                _ => false
            })) throw new InvalidArguments();
        if (schema.TryGetProperty("enum", out var allowed) &&
            !allowed.EnumerateArray().Any(option => JsonElement.DeepEquals(option, value))) throw new InvalidArguments();
        if (schema.TryGetProperty("const", out var constant) && !JsonElement.DeepEquals(constant, value))
            throw new InvalidArguments();
        if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var item))
            foreach (var element in value.EnumerateArray()) Validate(element, item);
        if (value.ValueKind != JsonValueKind.Object) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasProperties = schema.TryGetProperty("properties", out var properties);
        foreach (var p in value.EnumerateObject())
        {
            if (!names.Add(p.Name)) throw new InvalidArguments();
            if (hasProperties && properties.TryGetProperty(p.Name, out var shape)) Validate(p.Value, shape);
            else if (schema.TryGetProperty("additionalProperties", out var extra) && !extra.GetBoolean())
                throw new InvalidArguments();
        }
        if (schema.TryGetProperty("required", out var required))
            foreach (var name in required.EnumerateArray())
                if (!value.TryGetProperty(name.GetString()!, out _)) throw new InvalidArguments();
    }
}
