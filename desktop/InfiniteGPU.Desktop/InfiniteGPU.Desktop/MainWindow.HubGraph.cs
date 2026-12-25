using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Desktop.Services;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private readonly object _graphSync = new();
    private CancellationTokenSource? _graphImport;
    private Guid _importTask;

    private Task CancelImportAsync(JsonNode? payload)
    {
        if (Guid.TryParse(payload?["taskId"]?.GetValue<string>(), out var id)) CancelGraphImport(id);
        return Task.CompletedTask;
    }

    private void CancelGraphImport(Guid? id = null)
    {
        lock (_graphSync)
            if (id == null || _importTask == id) _graphImport?.Cancel();
    }

    private async Task<JsonNode?> ImportGraphAsync(JsonNode? payload)
    {
        var request = payload.Deserialize<GraphImport>(JsonSerializerOptions.Web) ?? throw new ArgumentException();
        using var source = new CancellationTokenSource();
        lock (_graphSync)
        {
            if (_isShuttingDown || _graphImport != null) throw new InvalidOperationException();
            _graphImport = source;
            _importTask = request.TaskId;
        }
        try
        {
            var graph = await _backgroundWorkService.ImportGraphAsync(request, source.Token);
            return JsonSerializer.SerializeToNode(graph, JsonSerializerOptions.Web);
        }
        catch (NotSupportedException)
        {
            return new JsonObject { ["error"] = "Choose a public model with an eligible license and a self-contained ONNX export. Check the file path." };
        }
        catch (InvalidDataException)
        {
            return new JsonObject { ["error"] = "Check that the ONNX export is complete and within the model size limit." };
        }
        finally
        {
            lock (_graphSync) _graphImport = null;
        }
    }
}
