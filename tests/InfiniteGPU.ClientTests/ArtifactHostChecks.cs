using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Updates;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

// Test doubles for the platform surface. The request handlers, bridge and download code are
// compiled from the desktop project. No WebView, shell, Windows dialog or registry is opened.
namespace Microsoft.UI.Dispatching
{
    internal sealed class DispatcherQueue
    {
        public bool HasThreadAccess { get; set; } = true;
        public static DispatcherQueue GetForCurrentThread() => new();
        public bool TryEnqueue(Action callback) { callback(); return true; }
    }
}

namespace Microsoft.UI.Xaml.Controls
{
    public sealed class WebView2
    {
        public CoreWebView2? CoreWebView2 { get; set; } = new();
        public Task EnsureCoreWebView2Async() => Task.CompletedTask;
    }
}

namespace Microsoft.Web.WebView2.Core
{
    public sealed class CoreWebView2
    {
        public string Source { get; set; } = InfiniteGPU.Desktop.Constants.Constants.FrontendUri.AbsoluteUri;
        public event Action<CoreWebView2, CoreWebView2WebMessageReceivedEventArgs>? WebMessageReceived;
        public event Action<CoreWebView2, CoreWebView2ContentLoadingEventArgs>? ContentLoading;
        public ConcurrentQueue<string> Responses { get; } = new();
        public bool FailPosting { get; set; }
        public bool FailBoot { get; set; }
        public string? InstalledScript { get; private set; }

        public Task<string> AddScriptToExecuteOnDocumentCreatedAsync(string text)
        {
            if (FailBoot) throw new InvalidOperationException("Synthetic failure during bridge setup.");
            InstalledScript = text;
            return Task.FromResult("script");
        }
        public void RemoveScriptToExecuteOnDocumentCreated(string id) => InstalledScript = null;
        public void PostWebMessageAsJson(string json)
        {
            if (FailPosting) throw new InvalidOperationException("Synthetic error while closing a window.");
            Responses.Enqueue(json);
        }
        // WinRT can wrap the same WebView2 in a different managed sender on every callback.
        // Capture the handlers to also simulate callbacks already queued at detach time.
        public Action PendingNavigation()
        {
            var notify = ContentLoading;
            return () => notify?.Invoke(new() { Source = Source }, new());
        }
        public Action PendingMessage(string text, string? source = null, params object[] additional)
        {
            var notify = WebMessageReceived;
            var args = new CoreWebView2WebMessageReceivedEventArgs(source ?? Source, text, additional);
            return () => notify?.Invoke(new() { Source = Source }, args);
        }
        public void Navigate() => PendingNavigation()();
        public void Receive(string text, string? source = null, params object[] additional) =>
            PendingMessage(text, source, additional)();
    }

    public sealed class CoreWebView2ContentLoadingEventArgs;
    public sealed record CoreWebView2WebMessageReceivedEventArgs(string Source, string WebMessageAsJson,
        IReadOnlyList<object>? AdditionalObjects);
}

namespace Microsoft.Windows.Storage.Pickers
{
    internal enum PickerLocationId { Downloads }
    internal sealed record SaveLocation(string Path);
    internal sealed class PickerOperation(Task<SaveLocation?> pending)
    {
        public Task<SaveLocation?> AsTask(CancellationToken ct) => pending.WaitAsync(ct);
        public System.Runtime.CompilerServices.TaskAwaiter<SaveLocation?> GetAwaiter() => pending.GetAwaiter();
    }
    internal sealed class FileSavePicker(int owner)
    {
        public static Func<Task<SaveLocation?>> Choose { get; set; } = () => Task.FromResult<SaveLocation?>(null);
        public string? SuggestedFileName { get; init; }
        public string? DefaultFileExtension { get; init; }
        public PickerLocationId SuggestedStartLocation { get; init; }
        public Dictionary<string, string[]> FileTypeChoices { get; } = [];
        public PickerOperation PickSaveFileAsync()
        {
            if (owner != 1 || string.IsNullOrEmpty(SuggestedFileName) ||
                FileTypeChoices.Values.Single().Single() != DefaultFileExtension)
                throw new InvalidOperationException("Invalid synthetic picker configuration.");
            return new PickerOperation(Choose());
        }
    }
}

namespace InfiniteGPU.Desktop.Constants
{
    internal static class Constants
    {
        internal static readonly Uri FrontendUri = new("https://frontend.invalid/");
    }
}

namespace InfiniteGPU.Desktop
{
    internal sealed class SyntheticBackground(HttpClient api, string token, string storageHost)
    {
        public Task<Uri> ResolveDownloadAsync(ArtifactDownload task, CancellationToken ct) =>
            task.ResolveAsync(api, token, storageHost, ct);
    }

    public sealed partial class MainWindow : IAsyncDisposable
    {
        private readonly HttpClient _downloadsHttp;
        private readonly CancellationTokenSource _downloads = new();
        private readonly IAttachmentPolicy _attachments;
        private readonly SyntheticBackground _backgroundWorkService;
        private bool _isShuttingDown;
        private int _consentOpen;
        private DispatcherQueue DispatcherQueue { get; } = new();
        private static class AppWindow { public const int Id = 1; }
        internal ConcurrentQueue<string> Events { get; } = new();

        internal MainWindow(SyntheticBackground background, HttpClient http, IAttachmentPolicy policy)
        {
            _backgroundWorkService = background;
            _downloadsHttp = http;
            _attachments = policy;
        }
        private Task EmitDownloadAsync(string name, object value)
        {
            if (name != "files:progress") throw new InvalidOperationException("Unexpected file event.");
            Events.Enqueue(JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
            return Task.CompletedTask;
        }
        internal void Register(WebViewCommunicationService bridge)
        {
            bridge.RegisterMethod("files:save", SaveArtifactAsync);
            bridge.RegisterMethod("files:cancel", CancelFileAsync);
        }

        internal Task<JsonNode?> SaveAsync(JsonNode? data) => SaveArtifactAsync(data);
        internal Task<JsonNode?> CancelAsync(JsonNode? data) => CancelFileAsync(data);
        internal Task Finished => _fileTask ?? Task.CompletedTask;

        public async ValueTask DisposeAsync()
        {
            _isShuttingDown = true;
            await _downloads.CancelAsync();
            await Finished;
            _fileStop?.Dispose();
            _downloads.Dispose();
        }
    }
}
