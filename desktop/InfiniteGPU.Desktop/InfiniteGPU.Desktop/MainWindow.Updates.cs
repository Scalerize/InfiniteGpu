using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Desktop.Services.Updates;
using Microsoft.UI.Xaml.Controls;
using WinRT.Interop;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private readonly CancellationTokenSource _downloads = new();
    private readonly HttpClient _downloadsHttp = VerifiedDownload.CreateClient();
    private readonly WindowsAttachment _attachments = new();
    private UpdateSession? _updates;
    private readonly bool _backgroundUpdates = UpdateLauncher.Available;
    private Task? _scheduledCheck;

    private void RegisterDownloads()
    {
        var version = typeof(MainWindow).Assembly.GetName().Version ?? throw new InvalidDataException("Missing desktop version.");
        var client = new UpdateClient(_downloadsHttp, _attachments, version, UpdateHandoff.Cache, ReleaseManifest.EmbeddedKey(),
            _backgroundUpdates ? UpdateLauncher.StartAsync : null);
        bool previousFailure = Environment.GetCommandLineArgs() is [_, UpdateHandoff.FailedArgument];
        _updates = new UpdateSession(client, state => _ = EmitDownloadAsync("updates:progress", state), previousFailure);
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
            UpdateLauncher.Clean(UpdateHandoff.Cache);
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

    private async Task<JsonNode?> OpenUpdateAsync(JsonNode? payload)
    {
        if (_isShuttingDown || !DispatcherQueue.HasThreadAccess || _updates == null ||
            Interlocked.Exchange(ref _consentOpen, 1) != 0) return null;
        try
        {
            if (_fileTask is { IsCompleted: false }) return JsonSerializer.SerializeToNode(_updates.State with { Error = "busy" }, JsonSerializerOptions.Web);
            var result = await _updates.OpenAsync(WindowNative.GetWindowHandle(this), ConfirmAsync,
                _backgroundWorkService.TryPauseForUpdateAsync, _downloads.Token);
            if (result.Phase == "opened")
                _ = PrepareForShutdownAsync();
            return JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web);
        }
        finally { Volatile.Write(ref _consentOpen, 0); }

        async Task<bool> ConfirmAsync(string version)
        {
            var confirmation = new ContentDialog
            {
                XamlRoot = AppWebView.XamlRoot, Title = $"Install InfiniteGPU {version}?",
                Content = _backgroundUpdates
                    ? "The download is verified. Sharing will pause and InfiniteGPU will reopen after the update. Windows may ask for permission and show an unknown publisher warning."
                    : "The download is verified. Sharing will pause and InfiniteGPU will close. Reopen it after Windows Installer finishes. Windows may show an unknown publisher warning.",
                PrimaryButtonText = _backgroundUpdates ? "Restart and update" : "Open installer", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            return await confirmation.ShowAsync() == ContentDialogResult.Primary && !_isShuttingDown;
        }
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
