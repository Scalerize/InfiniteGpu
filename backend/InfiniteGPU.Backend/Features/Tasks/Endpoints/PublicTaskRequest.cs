using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Tasks.Endpoints;

// Keep the app's fields at the top level, regardless of the order of the JSON properties.
[JsonConverter(typeof(PublicTaskRequest.Converter))]
internal abstract record PublicTaskRequest
{
    internal const string Onnx = "onnx";
    internal const string HuggingFace = "huggingface";

    internal sealed record Graph(TaskEndpoints.CreateTaskRequest Request) : PublicTaskRequest;
    internal sealed record Decoder(LanguageTaskRequest Request) : PublicTaskRequest;
    internal sealed record Inference(ManualModelRun Request) : PublicTaskRequest;

    private sealed class Converter : JsonConverter<PublicTaskRequest>
    {
        [Flags]
        private enum Field { Graph = 1, Decoder = 2, Inference = 4, Source = 8, Operation = 16, Target = 32 }

        // Reuse the contracts' actual JSON names, including naming policies and optional fields.
        // Intersecting their sets rejects a mixed request regardless of property order.
        private static readonly ConditionalWeakTable<JsonSerializerOptions, FrozenDictionary<string, Field>> Shapes = new();

        private static FrozenDictionary<string, Field> Build(JsonSerializerOptions options)
        {
            var comparer = options.PropertyNameCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var fields = new Dictionary<string, Field>(comparer);
            Register<TaskEndpoints.CreateTaskRequest>(Field.Graph);
            Register<LanguageTaskRequest>(Field.Decoder);
            Register<ManualModelRun>(Field.Inference);
            fields["source"] = Field.Source;
            fields["type"] = Field.Operation;
            fields["target"] = Field.Target;
            return fields.ToFrozenDictionary(comparer);

            void Register<T>(Field field)
            {
                foreach (var property in options.GetTypeInfo(typeof(T)).Properties)
                    if (property.Set != null)
                        fields[property.Name] = fields.GetValueOrDefault(property.Name) | field;
            }
        }

        public override PublicTaskRequest Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            // Inspect the envelope without copying large inline tensors or training data.
            var scan = reader;
            if (scan.TokenType != JsonTokenType.StartObject) throw new JsonException();
            string? source = null;
            TaskType? operation = null;
            var fields = Shapes.GetValue(options, Build);
            var seen = new HashSet<string>(fields.Comparer);
            var family = Field.Graph | Field.Decoder | Field.Inference;
            while (scan.Read() && scan.TokenType == JsonTokenType.PropertyName)
            {
                string name = scan.GetString()!;
                if (!fields.TryGetValue(name, out var field) || !seen.Add(name) || !scan.Read())
                    throw new JsonException("Unknown or duplicate property in the task request.");
                switch (field)
                {
                    case Field.Source:
                        if (scan.TokenType != JsonTokenType.String) throw new JsonException();
                        source = scan.GetString();
                        break;
                    case Field.Operation:
                        operation = JsonSerializer.Deserialize<TaskType>(ref scan, options);
                        break;
                    case Field.Target:
                        // Public keys can only address the network. Never turn a personal request
                        // into a billed network run by ignoring a top-level destination.
                        if (JsonSerializer.Deserialize<RunTarget>(ref scan, options) != RunTarget.Network)
                            throw new JsonException("For personal or mixed execution use the desktop.");
                        break;
                    default:
                        family &= field;
                        if (family == 0) throw new JsonException("Incompatible task fields.");
                        break;
                }
                // ASP.NET may supply a complete value before the last HTTP body segment.
                if (!scan.TrySkip()) throw new JsonException();
            }

            if (operation is not (TaskType.Inference or TaskType.Train)) throw new JsonException();
            if (family == Field.Inference && operation == TaskType.Inference && source is Onnx or HuggingFace)
            {
                var input = JsonSerializer.Deserialize<ManualModelRun>(ref reader, options);
                if (input?.Definition == null || input.Run == null ||
                    input.Definition.Source != null && input.Definition.Source != source)
                    throw new JsonException();
                return new Inference(input with { Definition = input.Definition with { Source = source } });
            }
            return (source, family) switch
            {
                (Onnx, Field.Graph) =>
                    new Graph(JsonSerializer.Deserialize<TaskEndpoints.CreateTaskRequest>(ref reader, options)),
                (HuggingFace, Field.Decoder) =>
                    new Decoder(JsonSerializer.Deserialize<LanguageTaskRequest>(ref reader, options)!),
                _ => throw new JsonException("Choose onnx or huggingface and supply the matching task fields.")
            };
        }

        public override void Write(Utf8JsonWriter writer, PublicTaskRequest value, JsonSerializerOptions options) =>
            throw new NotSupportedException("This is an inbound request contract.");
    }
}
