using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Delegation;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Runtime.Delegation;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private PythonSessions? _pythonSessions;
    private PythonSessions PythonTasks => _pythonSessions ??= new(new PythonHost(this));

    private void RegisterPythonSessions()
    {
        _webViewBridge.RegisterMethod("runtime:preparePython", PythonTasks.PrepareAsync);
        _webViewBridge.RegisterMethodWithObjects("runtime:quotePython", PythonTasks.QuoteAsync);
        _webViewBridge.RegisterMethod("runtime:startPython", PythonTasks.StartAsync);
        _webViewBridge.RegisterMethod("runtime:savePythonResults", PythonTasks.SaveAsync);
        _webViewBridge.RegisterMethod("runtime:cancelPython", PythonTasks.CancelAsync);
        _webViewBridge.RegisterMethod("runtime:pythonSessions", PythonTasks.ListAsync);
    }

    private sealed class PythonHost(MainWindow window) : IPythonSessionHost
    {
        private readonly Microsoft.UI.Dispatching.DispatcherQueue _queue = window.DispatcherQueue;
        public bool Available => DelegatedModule.IsAvailable;
        public bool HasAccess => _queue.HasThreadAccess;
        public bool Closing => window._isShuttingDown;
        public CancellationToken Lifetime => window._downloads.Token;

        public Task UpdateAccountAsync(string? token) => window._backgroundWorkService.UpdateAuthTokenAsync(token);
        public RegionApi CreateApi() => window._backgroundWorkService.CreateRegionApi();
        public bool TryOpenDialog() => Interlocked.Exchange(ref window._consentOpen, 1) == 0;
        public void EndDialog() => Volatile.Write(ref window._consentOpen, 0);
        public Task<LocalModuleBundle?> PickAsync(CancellationToken ct) => window.PickModuleAsync(true, ct);
        public Task<bool> ConfirmAsync(RegionQuoteDto quote, CancellationToken ct) => window.ConfirmPythonAsync(quote, ct);
        public async Task<string> SaveAsync(byte[] archive, CancellationToken ct) =>
            (await window.SaveModuleResultsAsync(archive, ct)).Status;

        // Only native file handles from this interaction are resolved on the dispatcher.
        public string[] ResolveInputs(IReadOnlyList<object> files) =>
            files.Select(item => item is CoreWebView2File file &&
                string.Equals(Path.GetExtension(file.Path), ".npy", StringComparison.OrdinalIgnoreCase)
                ? file.Path : throw new InvalidDataException()).ToArray();

        public Task<byte[]> ReadAsync(string path, int remaining, CancellationToken ct) =>
            CaptureFiles.ReadAsync(path, remaining, ct);

        public void Enqueue(Action update) => _queue.TryEnqueue(() => update());
        public void NotifyProgress()
        {
            if (window._bridgeReady && !window._isShuttingDown)
                _ = window.EmitDownloadAsync("runtime:pythonProgress", new { Version = 1 });
        }
    }

    private async Task<bool> ConfirmPythonAsync(RegionQuoteDto quote, CancellationToken ct)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = quote.Target switch
            {
                RunTarget.Personal => "Run on your devices?",
                RunTarget.Network => "Run on the network?",
                RunTarget.Mixed => "Run on your devices and the network?",
                _ => throw new ArgumentOutOfRangeException(nameof(quote))
            },
            DefaultButton = ContentDialogButton.Close,
            PrimaryButtonText = "Run",
            CloseButtonText = "Cancel",
            Content = quote.Target == RunTarget.Personal ? "No network charge." : $"Up to ${quote.MaximumUsd} USD."
        };
        return await dialog.ShowAsync().AsTask(ct) == ContentDialogResult.Primary;
    }
}
