using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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
        if (_isShuttingDown || !DispatcherQueue.HasThreadAccess || payload is not JsonObject { Count: 2 } request ||
            request["taskId"] is not JsonValue id || !id.TryGetValue<string>(out string? text) ||
            !Guid.TryParseExact(text, "D", out var taskId) || taskId == Guid.Empty ||
            request["mode"] is not JsonValue action || !action.TryGetValue<string>(out string? mode) ||
            mode is not ("export" or "run")) return Status("invalid");
        if (Interlocked.Exchange(ref _consentOpen, 1) != 0) return Status("busy");
        try
        {
            return await RunImportAsync(taskId, token => RunLocalModuleAsync(mode == "run", token));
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

    private async Task<LocalModuleReply> RunLocalModuleAsync(bool dynamicRun, CancellationToken stop)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stop, _downloads.Token);
        lifetime.CancelAfter(TimeSpan.FromMinutes(9));
        var ct = lifetime.Token;
        var bundle = await PickModuleAsync(dynamicRun, null, ct);
        if (bundle == null) return new("canceled");

        var approval = new LocalModuleApproval(Convert.FromHexString(bundle.SourceSha256), dynamicRun);
        var result = await CaptureWorker.RunLocalAsync(dir => bundle.Stage(dir, ct), approval,
            async (dir, token) =>
            {
                Task<byte[]> Read(string file, long max, CancellationToken cancel) =>
                    CaptureFiles.ReadAsync(Path.Combine(dir, file), max, cancel);
                var proof = await Read("manifest.json", 4 << 20, token).ConfigureAwait(false);
                if (dynamicRun)
                {
                    var archive = await LocalModuleResults.ArchiveAsync(bundle, proof, Read, token)
                        .ConfigureAwait(false);
                    return (Graph: (LocalModuleGraph?)null, Archive: (byte[]?)archive);
                }
                var graph = await Read("model.onnx", LocalModuleBundle.MaximumGraphBytes, token)
                    .ConfigureAwait(false);
                return (Graph: (LocalModuleGraph?)LocalModuleGraph.Verify(bundle, graph, proof, token),
                    Archive: (byte[]?)null);
            }, ct);
        ct.ThrowIfCancellationRequested();
        if (_isShuttingDown) return new("canceled");
        if (result.Graph is { } model) return new("ready", model.Graph, model.Signature, model.Sha256);
        return await SaveModuleResultsAsync(result.Archive!, ct);
    }

    private async Task<JsonNode?> PrepareModuleTrainingAsync(JsonNode? payload)
    {
        var request = payload.Deserialize<TrainingImport>(JsonSerializerOptions.Web);
        if (_isShuttingDown || !DispatcherQueue.HasThreadAccess ||
            request is not { Hub: null, Objective: not null } || request.TaskId == Guid.Empty)
            throw new ArgumentException();
        bool pick = request.SubtaskId == null;
        if (pick && Interlocked.Exchange(ref _consentOpen, 1) != 0)
            return new JsonObject { ["error"] = "Finish reviewing the current model first." };
        try
        {
            return await RunImportAsync(request.TaskId, async ct =>
            {
                var checkpoint = request.Checkpoint;
                if (pick && checkpoint != null)
                {
                    using var hub = new HubClient();
                    checkpoint = await checkpoint.PinAsync(hub, ct);
                }
                var approved = pick
                    ? await PickModuleAsync(false, checkpoint?.Description, ct, prepareTraining: true) : null;
                if (pick && approved == null) throw new OperationCanceledException();
                var local = request with { Local = true, ApprovedProgram = approved, Checkpoint = checkpoint };
                return await Task.Run(() => _backgroundWorkService.PrepareTrainingAsync(null, local, ct), ct);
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
                    "Could not reuse this preparation. Select and review your model again."
            };
        }
        finally { if (pick) Volatile.Write(ref _consentOpen, 0); }
    }

    private async Task<LocalModuleBundle?> PickModuleAsync(bool dynamicRun, string? binding, CancellationToken ct,
        bool prepareTraining = false)
    {
        var picker = new FileOpenPicker(AppWindow.Id);
        foreach (string extension in new[] { ".py", ".json", ".npy" })
            picker.FileTypeFilter.Add(extension);
        if (binding == null) picker.FileTypeFilter.Add(".safetensors");
        var selected = await picker.PickMultipleFilesAsync().AsTask(ct);
        if (_isShuttingDown || selected == null || selected.Count == 0) return null;
        ct.ThrowIfCancellationRequested();
        string[] paths = selected.Select(file => file.Path).ToArray();
        var bundle = await Task.Run(() =>
            LocalModuleBundle.ReadAsync(paths, dynamicRun, CaptureFiles.ReadAsync, ct, prepareTraining), ct);
        ct.ThrowIfCancellationRequested();
        if (prepareTraining && bundle.RequiresCheckpoint != (binding != null))
            throw new InvalidDataException("Choose a public checkpoint only for training with frozen weights.");
        if (_isShuttingDown || !await ApproveModuleAsync(bundle, binding, ct)) return null;
        ct.ThrowIfCancellationRequested();
        return bundle;
    }

    private async Task<bool> ApproveModuleAsync(LocalModuleBundle bundle, string? binding, CancellationToken ct)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = bundle.PreparesTraining ? "Prepare training on this PC?" :
                bundle.Dynamic ? "Run Python on this PC?" : binding != null ? "Export and save this graph?" : "Export this Python model?",
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonText = bundle.RequiresCheckpoint ? "Approve both steps" : bundle.PreparesTraining ? "Prepare once" :
                bundle.Dynamic ? "Run once" : binding != null ? "Export and save" : "Export once",
            CloseButtonText = "Cancel",
            IsPrimaryButtonEnabled = false
        };
        var description = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = "Only approve code you understand. It can read all the files below. " +
                (bundle.RequiresCheckpoint
                    ? "This code runs twice without network access, in separate isolated processes. The first selects weights by name. The second receives only those weights from the public checkpoint. "
                    : binding != null && !bundle.PreparesTraining && !bundle.Dynamic
                        ? "The app can reuse a verified graph on this PC for 30 minutes if the approved files and checkpoint are identical. Otherwise it runs this code once in isolation without network access. "
                        : "It runs once in an isolated process without network access. ") +
                (bundle.PreparesTraining ? $"Prepare SGD for {bundle.TrainingLabel}. The generated graphs and checkpoint can include data from the files. They are uploaded only when you submit the training request." :
                bundle.Dynamic ? "Save the results on this PC. Nothing will be uploaded." :
                    binding != null ? "The app will read the public weight headers and upload the exported ONNX graph to your account. The graph can contain data from the selected files." :
                    "The ONNX file can contain weights and data from these files. You can review your request before submitting it.")
        };
        var review = new TextBox
        {
            Text = (binding == null ? "" : "Public checkpoint\r\n" + binding + "\r\n\r\n") +
                (bundle.RequiresCheckpoint ? "Trainable parameters\r\n" + string.Join("\r\n", bundle.Parameters!) + "\r\n\r\n" : "") +
                string.Join("\r\n", bundle.Files.Select(file =>
                $"{file.Name} ({file.Bytes:N0} bytes)\r\nSHA-256 {file.Sha256}")) +
                "\r\n\r\nmodel.py\r\n" + bundle.Code,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
            Height = 248
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(review, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(review, ScrollBarVisibility.Auto);
        var confirm = new CheckBox { Content = "I reviewed and trust this code and these files." };
        confirm.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
        confirm.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = false;
        dialog.Content = new StackPanel { Spacing = 12, Children = { description, review, confirm } };
        return await dialog.ShowAsync().AsTask(ct) == ContentDialogResult.Primary && confirm.IsChecked == true;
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
