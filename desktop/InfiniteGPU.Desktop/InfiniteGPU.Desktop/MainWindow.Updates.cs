using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Desktop.Services.Updates;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource _downloads = new();
    private readonly HttpClient _downloadsHttp = VerifiedDownload.CreateClient();
    private readonly WindowsAttachment _attachments = new();
    private UpdateSession? _updates;
    private readonly bool _backgroundUpdates = WindowsPackage.Installed;
    private Task? _scheduledCheck;

    private void RegisterDownloads()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version ?? throw new InvalidDataException("Missing desktop version.");
        var client = new UpdateClient(_downloadsHttp, _attachments, version, WindowsPackage.Cache, ReleaseManifest.EmbeddedKey(),
            PrepareRestartAsync);
        _updates = new UpdateSession(client, state => _ = EmitDownloadAsync("updates:progress", state));
        _webViewBridge.RegisterMethod("updates:status", _ => StateAsync(_updates.State));
        _webViewBridge.RegisterMethod("updates:start", _ => StateAsync(_updates.Start()));
        _webViewBridge.RegisterMethod("updates:cancel", _ => StateAsync(_updates.Cancel()));
        _webViewBridge.RegisterMethod("updates:open", OpenUpdateAsync);
        _webViewBridge.RegisterMethod("files:save", SaveArtifactAsync);
        _webViewBridge.RegisterMethod("files:cancel", CancelFileAsync);
        if (_backgroundUpdates) _scheduledCheck = MonitorUpdatesAsync(_updates, _downloads.Token);

        static Task<JsonNode?> StateAsync(UpdateState value) =>
            Task.FromResult(JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web));
    }

    private static async Task MonitorUpdatesAsync(UpdateSession session, CancellationToken ct)
    {
        try
        {
            // The updater may still be terminating when it reopens the app.
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                session.Start(automatic: true);
                await Task.Delay(TimeSpan.FromMinutes(360 + Random.Shared.Next(30)), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task EmitDownloadAsync(string name, object value)
    {
        try
        {
            if (!_isShuttingDown && _bridgeReady)
                await _webViewBridge.DispatchEventAsync(name, value).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            // A navigation or shutdown may detach the page during the transfer. The state remains queryable.
        }
    }

    private Action? _restart;
    private FileStream? _restartLock;

    private async Task<bool> PrepareRestartAsync(ValidatedPackage package, Func<Task<bool>> pause, CancellationToken ct)
    {
        // UpdateClient still owns its verified read handle here. Keep the same file
        // protected against replacement through shutdown and Velopack's launch.
        var restart = WindowsPackage.PrepareRestart(package);
        var held = File.OpenRead(package.File.Path);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!await pause().ConfigureAwait(false)) return false;
            ct.ThrowIfCancellationRequested();
            _restartLock = held;
            _restart = restart;
            return true;
        }
        finally
        {
            if (_restartLock != held) held.Dispose();
        }
    }

    private async Task<JsonNode?> OpenUpdateAsync(JsonNode? payload)
    {
        if (_isShuttingDown || !DispatcherQueue.HasThreadAccess || _updates == null ||
            Interlocked.Exchange(ref _consentOpen, 1) != 0) return null;
        try
        {
            if (_fileTask is { IsCompleted: false }) return JsonSerializer.SerializeToNode(_updates.State with { Error = "busy" }, JsonSerializerOptions.Web);
            var result = await _updates.OpenAsync(
                _backgroundWorkService.TryPauseForUpdateAsync, _downloads.Token);
            if (result.Phase == "opened" && !_isShuttingDown)
                _ = PrepareForShutdownAsync(_restart);
            return JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web);
        }
        finally { Volatile.Write(ref _consentOpen, 0); }
    }

    private async Task StopDownloadsAsync()
    {
        await _downloads.CancelAsync();
        if (_scheduledCheck != null) await _scheduledCheck;
        if (_fileTask != null) await _fileTask;
        _fileStop?.Dispose();
        if (_updates != null) await _updates.DisposeAsync();
        _downloadsHttp.Dispose();
        _downloads.Dispose();
    }
}
