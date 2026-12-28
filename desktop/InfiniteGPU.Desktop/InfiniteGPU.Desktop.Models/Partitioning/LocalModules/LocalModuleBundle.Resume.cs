using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class LocalModuleBundle
{
    internal Task<LocalModuleBundle> ForDelegatedTrainingAsync(CancellationToken ct)
    {
        if (!PreparesTraining || RequiresCheckpoint || _request.Training?.Loss == null ||
            _request.Training.Parameters is { Length: 0 })
            throw new NotSupportedException("A scalar loss and trainable module weights are required.");
        var files = new Dictionary<string, byte[]>(_files, StringComparer.Ordinal);
        var request = JsonNode.Parse(WithoutBom(files["request.json"])) as JsonObject ?? throw Invalid();
        // Keep the selected program and loss. The isolated runtime differentiates one
        // real batch. The C# sender owns both the optimizer and the new checkpoint.
        if (request["training"] is not JsonObject training || !training.Remove("artifacts")) throw Invalid();
        files["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request, Json);
        return ReadAsync(files.Keys.ToArray(), true, (name, _, _) => Task.FromResult(files[name]), ct,
            editableInputs: true, trainingInputs: true);
    }

    internal Task<LocalModuleBundle> ContinueTrainingAsync(byte[] state, CancellationToken ct)
    {
        if (!Dynamic || !Gradients || state.Length > MaximumResultBytes) throw Invalid();
        var request = JsonNode.Parse(WithoutBom(_files["request.json"])) as JsonObject ?? throw Invalid();
        request["source"]!["weights"] = "state.safetensors";
        var files = new Dictionary<string, byte[]>(_files, StringComparer.Ordinal)
        {
            ["request.json"] = JsonSerializer.SerializeToUtf8Bytes(request, Json),
            ["state.safetensors"] = state
        };
        return ReadAsync(files.Keys.ToArray(), true, (name, _, _) => Task.FromResult(files[name]), ct);
    }

    internal byte[] ResumeRequest()
    {
        if (!Dynamic || !Gradients) throw Invalid();
        var request = JsonNode.Parse(WithoutBom(_files["request.json"])) as JsonObject ?? throw Invalid();
        request["source"]!["weights"] = "state.safetensors";
        request["training"]!["artifacts"] = "sgd";
        foreach (var input in request["inputs"]!.AsArray()) input!.AsObject().Remove("file");
        return JsonSerializer.SerializeToUtf8Bytes(request, Json);
    }
}
