using System;
using System.IO;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Desktop.Services.Updates;
using Microsoft.Windows.Storage.Pickers;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _fileStop;
    private Task? _fileTask;
    private Guid _fileId;

    private Task<JsonNode?> CancelFileAsync(JsonNode? input)
    {
        if (!_isShuttingDown && DispatcherQueue.HasThreadAccess && input is JsonObject { Count: 1 } request &&
            request["id"] is JsonValue json && json.TryGetValue<string>(out string? id) &&
            Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty && value == _fileId)
            _fileStop?.Cancel();
        return Task.FromResult<JsonNode?>(null);
    }

    private async Task<JsonNode?> SaveArtifactAsync(JsonNode? input)
    {
        if (_isShuttingDown || !DispatcherQueue.HasThreadAccess || input is not JsonObject { Count: 2 } request ||
            request["reference"] is not JsonValue key ||
            !key.TryGetValue<string>(out var value) || ArtifactDownload.Parse(value) is not { } target ||
            request["id"] is not JsonValue json || !json.TryGetValue<string>(out var id) ||
            !Guid.TryParseExact(id, "D", out var requestId) || requestId == Guid.Empty)
            return JsonValue.Create("unsupported");
        if (_fileTask is { IsCompleted: false } || Interlocked.Exchange(ref _consentOpen, 1) != 0)
            return JsonValue.Create("busy");
        bool started = false;
        try
        {
            // Register before opening the picker. A cancel, shutdown or abandoned bridge call
            // must not allow a late picker result to start a new authenticated transfer.
            _fileStop?.Dispose();
            _fileStop = CancellationTokenSource.CreateLinkedTokenSource(_downloads.Token);
            _fileId = requestId;
            var ct = _fileStop.Token;
            _fileStop.CancelAfter(TimeSpan.FromSeconds(110)); // The bridge request expires at 120 s.
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = target.SuggestedName, DefaultFileExtension = target.Extension,
                SuggestedStartLocation = PickerLocationId.Downloads
            };
            picker.FileTypeChoices.Add("Task data", new[] { target.Extension });
            var location = await picker.PickSaveFileAsync().AsTask(ct);
            if (_isShuttingDown || ct.IsCancellationRequested || location == null) return JsonValue.Create("canceled");
            if (!target.IsLocal(location.Path)) return JsonValue.Create("invalid");
            // Do not truncate a local file, even if a picker has already asked about replacement.
            if (File.Exists(location.Path)) return JsonValue.Create("exists");
            _fileStop.CancelAfter(TimeSpan.FromHours(2));
            ct.ThrowIfCancellationRequested();
            _fileTask = DownloadArtifactAsync(target, location.Path, requestId, ct);
            started = true;
            return JsonValue.Create("started");
        }
        catch (OperationCanceledException) { return JsonValue.Create("canceled"); }
        catch (Exception) { return JsonValue.Create("failed"); }
        finally
        {
            if (!started)
            {
                _fileId = Guid.Empty;
                _fileStop?.Dispose();
                _fileStop = null;
            }
            Volatile.Write(ref _consentOpen, 0);
        }
    }

    private async Task DownloadArtifactAsync(ArtifactDownload task, string path, Guid id, CancellationToken ct)
    {
        string phase;
        try
        {
            var uri = await _backgroundWorkService.ResolveDownloadAsync(task, ct).ConfigureAwait(false);
            await task.SaveAsync(_downloadsHttp, _attachments, uri, path,
                (received, total) => _ = EmitDownloadAsync("files:progress", new { id, phase = "downloading", received, total }), ct)
                .ConfigureAwait(false);
            phase = "saved";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { phase = "canceled"; }
        catch (Exception) { phase = "failed"; }
        await EmitDownloadAsync("files:progress", new { id, phase }).ConfigureAwait(false);
    }
}
