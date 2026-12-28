using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.Windows.Storage.Pickers;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private sealed record LocalModuleReply(string Status, byte[]? Graph = null,
        OnnxSignature? Signature = null, string? Sha256 = null);

    private async Task<JsonNode?> HandleLocalModuleAsync(JsonNode? payload)
    {
        static JsonNode? Status(string value) =>
            JsonSerializer.SerializeToNode(new LocalModuleReply(value), JsonSerializerOptions.Web);

        // A web message never specifies a path, an approval, code, arguments or output bytes.
        if (_isShuttingDown || !DispatcherQueue.HasThreadAccess || payload is not JsonObject { Count: 1 } request ||
            request["taskId"] is not JsonValue id || !id.TryGetValue<string>(out string? text) ||
            !Guid.TryParseExact(text, "D", out var taskId) || taskId == Guid.Empty) return Status("invalid");
        if (Interlocked.Exchange(ref _consentOpen, 1) != 0) return Status("busy");
        try
        {
            return await RunImportAsync(taskId, ExportModuleAsync);
        }
        catch (OperationCanceledException) { return Status("canceled"); }
        catch (TimeoutException) { return Status("timeout"); }
        catch (Exception error) when (error is JsonException or InvalidDataException or ArgumentException)
        {
            return Status("invalid");
        }
        catch (NotSupportedException) { return Status("unsupported"); }
        catch (Exception) { return Status("failed"); }
        finally { Volatile.Write(ref _consentOpen, 0); }
    }

    private async Task<LocalModuleReply> ExportModuleAsync(CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, _downloads.Token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(9));
        var ct = lifetime.Token;
        var bundle = await PickModuleAsync(false, ct);
        if (bundle == null) return new("canceled");

        var approval = new LocalModuleApproval(Convert.FromHexString(bundle.SourceSha256));
        var model = await CaptureWorker.ExportModuleAsync(dir => bundle.Stage(dir, ct), approval,
            async (dir, token) =>
            {
                Task<byte[]> Read(string file, long max, CancellationToken cancel) =>
                    CaptureFiles.ReadAsync(Path.Combine(dir, file), max, cancel);
                var proof = await Read("manifest.json", 4 << 20, token).ConfigureAwait(false);
                var graph = await Read("model.onnx", LocalModuleBundle.MaximumGraphBytes, token)
                    .ConfigureAwait(false);
                return LocalModuleGraph.Verify(bundle, graph, proof, token);
            }, ct);
        ct.ThrowIfCancellationRequested();
        if (_isShuttingDown) return new("canceled");
        return new("ready", model.Graph, model.Signature, model.Sha256);
    }

    private async Task<JsonNode?> PrepareModuleTrainingAsync(JsonNode? payload)
    {
        var request = payload.Deserialize<TrainingImport>(JsonSerializerOptions.Web);
        if (_isShuttingDown || !DispatcherQueue.HasThreadAccess ||
            request is not { Hub: null, Objective: not null } || request.TaskId == Guid.Empty)
            throw new ArgumentException();
        bool pick = request.SubtaskId == null;
        if (pick && Interlocked.Exchange(ref _consentOpen, 1) != 0)
            return new JsonObject { ["error"] = "Finish choosing your model files first." };
        try
        {
            long account = PythonTasks.AccountGeneration;
            return await RunImportAsync<object?>(request.TaskId, async ct =>
            {
                var checkpoint = request.Checkpoint;
                if (pick && checkpoint != null)
                {
                    using var hub = new HubClient();
                    checkpoint = await checkpoint.PinAsync(hub, ct);
                }
                var approved = pick
                    ? await PickModuleAsync(false, ct, prepareTraining: true, externalWeights: checkpoint != null) : null;
                if (pick && approved == null) throw new OperationCanceledException();
                var local = request with { Local = true, ApprovedProgram = approved, Checkpoint = checkpoint };
                try
                {
                    return await Task.Run(() => _backgroundWorkService.PrepareTrainingAsync(null, local, ct), ct);
                }
                catch (DynamicCaptureRequiredException) when (pick && checkpoint == null && PythonTasks.Available &&
                    approved != null && payload?["delegation"] is JsonObject delegation)
                {
                    return await PythonTasks.PrepareTrainingAsync(delegation, request.TaskId, request.Personal,
                        approved, account, ct);
                }
            });
        }
        catch (OperationCanceledException)
        {
            return new JsonObject { ["error"] = "Training preparation canceled." };
        }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or
            System.Net.Http.HttpRequestException or NotSupportedException or TimeoutException or
            InvalidOperationException or ArgumentException)
        {
            return new JsonObject
            {
                ["error"] = pick ? "Check the selected module, its weights and its SGD training settings." :
                    "Could not reuse this preparation. Choose your model files again."
            };
        }
        finally { if (pick) Volatile.Write(ref _consentOpen, 0); }
    }

    private async Task<LocalModuleBundle?> PickModuleAsync(bool editableInputs, CancellationToken ct,
        bool prepareTraining = false, bool externalWeights = false)
    {
        var picker = new FileOpenPicker(AppWindow.Id);
        picker.FileTypeFilter.Add(".py");
        picker.FileTypeFilter.Add(".json");
        if (!externalWeights) picker.FileTypeFilter.Add(".safetensors");
        var selected = await picker.PickMultipleFilesAsync().AsTask(ct);
        if (_isShuttingDown || selected == null || selected.Count == 0) return null;
        ct.ThrowIfCancellationRequested();
        string[] paths = selected.Select(file => file.Path).ToArray();
        var bundle = await Task.Run(() =>
            LocalModuleBundle.ReadAsync(paths, editableInputs, CaptureFiles.ReadAsync, ct, prepareTraining,
                editableInputs: editableInputs, omitSamples: !editableInputs), ct);
        ct.ThrowIfCancellationRequested();
        if (prepareTraining && bundle.RequiresCheckpoint != externalWeights)
            throw new InvalidDataException("Choose a public checkpoint only for training with frozen weights.");
        // The native picker is the only source of model files. Keep the immutable
        // snapshot across steps so a change on disk cannot change the selected code.
        return _isShuttingDown ? null : bundle;
    }

    private async Task<LocalModuleReply> SaveModuleResultsAsync(byte[] archive, CancellationToken ct)
    {
        var picker = new FileSavePicker(AppWindow.Id)
        {
            SuggestedFileName = "model-results", DefaultFileExtension = ".zip",
            SuggestedStartLocation = PickerLocationId.Downloads
        };
        picker.FileTypeChoices.Add("NumPy results", new[] { ".zip" });
        var destination = await picker.PickSaveFileAsync().AsTask(ct);
        if (_isShuttingDown || destination == null) return new("canceled");
        string path = destination.Path;
        ct.ThrowIfCancellationRequested();
        CaptureFiles.RequireLocalPath(path);
        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            return new("invalid");
        if (File.Exists(path) || Directory.Exists(path)) return new("exists");
        // Publish a complete result only, without ever truncating or replacing an existing file.
        string temp = Path.Combine(Path.GetDirectoryName(path)!, $".InfiniteGPU-{Guid.NewGuid():N}.tmp");
        bool created = false;
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                8192, FileOptions.Asynchronous))
            {
                created = true;
                await stream.WriteAsync(archive, ct);
            }
            ct.ThrowIfCancellationRequested();
            CaptureFiles.RequireLocalPath(path);
            File.Move(temp, path, overwrite: false);
            created = false;
            return new("saved");
        }
        finally
        {
            if (created) File.Delete(temp);
        }
    }
}
