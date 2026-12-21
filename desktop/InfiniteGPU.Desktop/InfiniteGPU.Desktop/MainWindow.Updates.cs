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

    private void RegisterDownloads()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "InfiniteGPU", "Updates", "stable");
        var version = typeof(MainWindow).Assembly.GetName().Version ?? throw new InvalidDataException("Missing desktop version.");
        var client = new UpdateClient(_downloadsHttp, _attachments, version, root, ReleaseManifest.EmbeddedKey());
        _updates = new UpdateSession(client, state => _ = EmitDownloadAsync("updates:progress", state));
        _webViewBridge.RegisterMethod("updates:status", _ => StateAsync(_updates.State));
        _webViewBridge.RegisterMethod("updates:start", _ => StateAsync(_updates.Start()));
        _webViewBridge.RegisterMethod("updates:cancel", _ => StateAsync(_updates.Cancel()));
        _webViewBridge.RegisterMethod("updates:open", OpenUpdateAsync);
        _webViewBridge.RegisterMethod("files:save", SaveArtifactAsync);
        _webViewBridge.RegisterMethod("files:cancel", CancelFileAsync);

        static Task<JsonNode?> StateAsync(UpdateState value) =>
            Task.FromResult(JsonSerializer.SerializeToNode(value, JsonSerializerOptions.Web));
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
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = PrepareForShutdownAsync());
            return JsonSerializer.SerializeToNode(result, JsonSerializerOptions.Web);
        }
        finally { Volatile.Write(ref _consentOpen, 0); }

        async Task<bool> ConfirmAsync(string version)
        {
            var confirmation = new ContentDialog
            {
                XamlRoot = AppWebView.XamlRoot, Title = $"Install InfiniteGPU {version}?",
                Content = "The release signature and file have been verified. This will pause sharing, open Windows Installer and close InfiniteGPU. Windows may show an unknown publisher warning because the installer is unsigned.",
                PrimaryButtonText = "Open installer", CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Close
            };
            return await confirmation.ShowAsync() == ContentDialogResult.Primary && !_isShuttingDown;
        }
    }

    private async Task StopDownloadsAsync()
    {
        await _downloads.CancelAsync();
        if (_fileTask != null) await _fileTask;
        _fileStop?.Dispose();
        if (_updates != null) await _updates.DisposeAsync();
        _downloadsHttp.Dispose();
        _downloads.Dispose();
    }
}
