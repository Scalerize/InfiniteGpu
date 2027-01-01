using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace InfiniteGPU.Desktop.Services
{
    public sealed class WebViewCommunicationService : IDisposable
    {
        private readonly Dictionary<string, List<Func<JsonNode?, Task>>> _eventHandlers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Func<JsonNode?, Task<JsonNode?>>> _methodHandlers = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Func<JsonNode?, IReadOnlyList<object>, Task<JsonNode?>>> _methodHandlersWithObjects = new(StringComparer.OrdinalIgnoreCase);
        private readonly JsonSerializerOptions _serializerOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        };
        private readonly object _syncRoot = new();
        private readonly DispatcherQueue _dispatcherQueue;

        private Subscription? _subscription;
        private long _document;
        private bool _disposed;

        public WebViewCommunicationService()
        {
            _dispatcherQueue = DispatcherQueue.GetForCurrentThread()
                ?? throw new InvalidOperationException("WebViewCommunicationService must be created on the UI thread.");
        }

        public async Task AttachAsync(WebView2 webView)
        {
            ArgumentNullException.ThrowIfNull(webView);
            EnsureNotDisposed();

            await RunOnUIThreadAsync(async () =>
            {
                EnsureNotDisposed();

                if (webView.CoreWebView2 is null)
                {
                    await webView.EnsureCoreWebView2Async();
                }

                var core = webView.CoreWebView2 ?? throw new InvalidOperationException("WebView2 core is not available.");

                Subscription subscription;
                lock (_syncRoot)
                {
                    EnsureNotDisposed();
                    if (ReferenceEquals(_subscription?.Core, core))
                    {
                        return;
                    }

                    DetachCoreUnsafe();
                    _subscription = subscription = new Subscription(this, core);
                }

                var frontend = JsonSerializer.Serialize(Constants.Constants.FrontendUri.GetLeftPart(UriPartial.Authority));
                var fallback = JsonSerializer.Serialize(BridgeOrigin.ErrorPage.AbsoluteUri);
                var script = $"if (window.top === window && (location.origin === {frontend} || location.href === {fallback})) {{\n{BridgeBootstrapScript}\n}}";
                string scriptId;
                try
                {
                    core.WebMessageReceived += subscription.OnMessage;
                    core.ContentLoading += subscription.OnContentLoading;
                    scriptId = await core.AddScriptToExecuteOnDocumentCreatedAsync(script);
                }
                catch (Exception)
                {
                    lock (_syncRoot)
                    {
                        if (ReferenceEquals(_subscription, subscription)) DetachCoreUnsafe();
                    }
                    throw new InvalidOperationException("The desktop bridge could not be prepared.");
                }

                lock (_syncRoot)
                {
                    if (!_disposed && ReferenceEquals(_subscription, subscription)) subscription.ScriptId = scriptId;
                    else RemoveScript(core, scriptId);
                }
            }).ConfigureAwait(false);
        }

        public void RegisterEventHandler(string eventName, Func<JsonNode?, Task> handler)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
            ArgumentNullException.ThrowIfNull(handler);
            EnsureNotDisposed();

            lock (_syncRoot)
            {
                if (!_eventHandlers.TryGetValue(eventName, out var handlers))
                {
                    handlers = new List<Func<JsonNode?, Task>>();
                    _eventHandlers[eventName] = handlers;
                }

                handlers.Add(handler);
            }
        }

        public void RegisterMethod(string methodName, Func<JsonNode?, Task<JsonNode?>> handler)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(methodName);
            ArgumentNullException.ThrowIfNull(handler);
            EnsureNotDisposed();

            lock (_syncRoot)
            {
                _methodHandlers[methodName] = handler;
            }
        }

        public void RegisterMethodWithObjects(string methodName, Func<JsonNode?, IReadOnlyList<object>, Task<JsonNode?>> handler)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(methodName);
            ArgumentNullException.ThrowIfNull(handler);
            EnsureNotDisposed();

            lock (_syncRoot)
            {
                _methodHandlersWithObjects[methodName] = handler;
            }
        }

        public Task DispatchEventAsync(string eventName, object? payload = null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(eventName);
            EnsureNotDisposed();

            long document = Interlocked.Read(ref _document);
            var message = new BridgeOutboundMessage("event-dispatch", eventName, payload);
            var json = JsonSerializer.Serialize(message, _serializerOptions);

            return RunOnUIThreadAsync(() =>
            {
                if (!_disposed && document == _document && _subscription?.Core is { } core &&
                    BridgeOrigin.IsFrontend(core.Source, Constants.Constants.FrontendUri))
                    core.PostWebMessageAsJson(json);
            });
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            var requiresDetach = false;

            lock (_syncRoot)
            {
                if (_disposed)
                {
                    return;
                }

                requiresDetach = _subscription is not null;
                _disposed = true;
            }

            if (!requiresDetach)
            {
                return;
            }

            if (_dispatcherQueue.HasThreadAccess)
            {
                lock (_syncRoot)
                {
                    DetachCoreUnsafe();
                }

                return;
            }

            RunOnUIThreadAsync(() =>
            {
                lock (_syncRoot)
                {
                    DetachCoreUnsafe();
                }
            }).GetAwaiter().GetResult();
        }

        private void DetachCoreUnsafe()
        {
            Interlocked.Increment(ref _document);
            if (_subscription is not { } previous) return;
            _subscription = null;
            try { previous.Core.WebMessageReceived -= previous.OnMessage; }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            try { previous.Core.ContentLoading -= previous.OnContentLoading; }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
            if (previous.ScriptId is { Length: > 0 } id) RemoveScript(previous.Core, id);
        }

        private static void RemoveScript(CoreWebView2 core, string id)
        {
            try { core.RemoveScriptToExecuteOnDocumentCreated(id); }
            catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }

        // WinRT can project the same native WebView2 as a new managed sender for every event.
        // Use the subscription as the identity, including for callbacks queued before detach.
        private sealed class Subscription(WebViewCommunicationService owner, CoreWebView2 core)
        {
            internal CoreWebView2 Core { get; } = core;
            internal string? ScriptId { get; set; }

            private bool IsCurrent => !owner._disposed && ReferenceEquals(owner._subscription, this);

            internal void OnContentLoading(CoreWebView2 sender, CoreWebView2ContentLoadingEventArgs args)
            {
                if (IsCurrent) Interlocked.Increment(ref owner._document);
            }

            internal async void OnMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
            {
                try
                {
                    if (IsCurrent) await owner.ReceiveAsync(Core, args).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // This WinRT event has no caller to observe exceptions. Malformed JSON or
                    // a dropped WebView must not stop the app or expose native error details.
                }
            }
        }

        private void EnsureNotDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(WebViewCommunicationService));
            }
        }

        private static bool ValidId(string? id) =>
            id is { Length: > 0 and <= 16 } && id.All(char.IsAsciiDigit) ||
            id is { Length: 36 } && Guid.TryParseExact(id, "D", out _);

        private async Task ReceiveAsync(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            var origin = Constants.Constants.FrontendUri;
            var approved = BridgeOrigin.IsFrontend(args.Source, origin) && BridgeOrigin.IsFrontend(sender.Source, origin);
            if (!approved && !(BridgeOrigin.IsErrorPage(args.Source) && BridgeOrigin.IsErrorPage(sender.Source)))
                return;

            if (args.WebMessageAsJson is not { Length: > 0 and <= 131072 } text ||
                JsonNode.Parse(text) is not JsonObject message ||
                message["type"] is not JsonValue type || !type.TryGetValue<string>(out var messageType) ||
                message["name"] is not JsonValue name || !name.TryGetValue<string>(out var method) ||
                method is not { Length: > 0 and <= 128 })
            {
                return;
            }

            if (!approved && (messageType != "event" || method is not ("error:retry" or "error:close")))
                return;
            if (method.StartsWith("tools:", StringComparison.OrdinalIgnoreCase) &&
                (System.Text.Encoding.UTF8.GetByteCount(text) > InfiniteGPU.ClientBridge.BridgeContract.MaxMessageBytes ||
                 args.AdditionalObjects?.Count > 0))
                return;

            switch (messageType)
            {
                case "event":
                    await HandleIncomingEventAsync(message).ConfigureAwait(false);
                    break;
                case "method" when message["requestId"] is JsonValue json && json.TryGetValue<string>(out var id) && ValidId(id):
                    await HandleMethodInvocationAsync(method, id, message["payload"], args.AdditionalObjects, _document)
                        .ConfigureAwait(false);
                    break;
            }
        }

        private Task HandleIncomingEventAsync(JsonNode message)
        {
            var eventName = message["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(eventName))
            {
                return Task.CompletedTask;
            }

            List<Func<JsonNode?, Task>>? handlers;
            lock (_syncRoot)
            {
                if (!_eventHandlers.TryGetValue(eventName, out handlers) || handlers.Count == 0)
                {
                    return Task.CompletedTask;
                }

                handlers = handlers.ToList();
            }

            var payload = message["payload"];
            return InvokeHandlersSequentiallyAsync(handlers, payload);
        }

        private static async Task InvokeHandlersSequentiallyAsync(IEnumerable<Func<JsonNode?, Task>> handlers, JsonNode? payload)
        {
            foreach (var handler in handlers)
            {
                try
                {
                    await handler(payload).ConfigureAwait(false);
                }
                catch
                {
                    // Swallow handler exceptions to avoid disrupting other subscribers.
                }
            }
        }

        private async Task HandleMethodInvocationAsync(string name, string id, JsonNode? payload,
            IReadOnlyList<object>? additionalObjects, long document)
        {
            Func<JsonNode?, IReadOnlyList<object>, Task<JsonNode?>>? withObjects;
            Func<JsonNode?, Task<JsonNode?>>? handler;
            lock (_syncRoot)
            {
                _methodHandlersWithObjects.TryGetValue(name, out withObjects);
                _methodHandlers.TryGetValue(name, out handler);
            }

            // Exceptions and reflected method names can contain credentials, signed URLs and paths.
            // Return fixed values, keeping the original error entirely on the native side.
            BridgeMethodResponse response;
            if (withObjects is null && handler is null)
                response = Error("MethodNotFound", "This desktop action is unavailable.");
            else
            {
                try
                {
                    var value = withObjects is not null
                        ? await withObjects(payload, additionalObjects ?? Array.Empty<object>()).ConfigureAwait(false)
                        : await handler!(payload).ConfigureAwait(false);
                    response = new BridgeMethodResponse("methodResponse", id, "success", value, null, null);
                }
                catch (OperationCanceledException) { response = Error("AbortError", "The operation was canceled."); }
                catch (Exception) { response = Failed(); }
            }

            string json;
            try { json = JsonSerializer.Serialize(response, _serializerOptions); }
            catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                json = JsonSerializer.Serialize(Failed(), _serializerOptions);
            }
            await RunOnUIThreadAsync(() =>
            {
                if (!_disposed && document == _document && _subscription?.Core is { } core &&
                    BridgeOrigin.IsFrontend(core.Source, Constants.Constants.FrontendUri))
                    core.PostWebMessageAsJson(json);
            }).ConfigureAwait(false);

            BridgeMethodResponse Error(string kind, string message) =>
                new("methodResponse", id, "error", null, kind, message);
            BridgeMethodResponse Failed() => Error("DesktopBridgeError", "The desktop action could not be completed.");
        }

        private Task RunOnUIThreadAsync(Action action)
        {
            if (_dispatcherQueue.HasThreadAccess)
            {
                action();
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!_dispatcherQueue.TryEnqueue(() =>
            {
                try
                {
                    action();
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
            {
                tcs.TrySetException(new InvalidOperationException("Failed to enqueue work on the UI thread."));
            }

            return tcs.Task;
        }

        private Task RunOnUIThreadAsync(Func<Task> asyncAction)
        {
            if (_dispatcherQueue.HasThreadAccess)
            {
                return asyncAction();
            }

            var tcs = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);

            if (!_dispatcherQueue.TryEnqueue(async () =>
            {
                try
                {
                    await asyncAction().ConfigureAwait(false);
                    tcs.TrySetResult(null);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }))
            {
                tcs.TrySetException(new InvalidOperationException("Failed to enqueue work on the UI thread."));
            }

            return tcs.Task;
        }

        private const string BridgeBootstrapScript = """
(() => {
    if (window.DesktopBridge || !window.chrome || !window.chrome.webview) {
        return;
    }

    const pendingRequests = new Map();
    let requestCounter = 0;

    function toRequestId() {
        if (typeof window.crypto?.randomUUID === "function") return window.crypto.randomUUID();
        requestCounter += 1;
        return requestCounter.toString();
    }

    function addHandler(eventName, handler) {
        if (typeof handler !== "function") {
            throw new Error("Handler must be a function.");
        }

        const wrapped = (event) => handler(event.detail);
        handler.__desktopBridgeWrapper = wrapped;
        document.addEventListener(`desktop-bridge:${eventName}`, wrapped);
    }

    function removeHandler(eventName, handler) {
        const wrapped = handler?.__desktopBridgeWrapper ?? handler;
        if (typeof wrapped !== "function") {
            return;
        }

        document.removeEventListener(`desktop-bridge:${eventName}`, wrapped);
    }

    const bridge = {
        invoke(methodName, payload) {
            if (typeof methodName !== "string" || !methodName) {
                return Promise.reject(new Error("Method name must be a non-empty string."));
            }

            const requestId = toRequestId();

            const message = {
                type: "method",
                name: methodName,
                requestId,
                payload: payload ?? null
            };

            return new Promise((resolve, reject) => {
                // A model transfer is cancellable and may outlast a normal bridge call.
                const timer = ["runtime:importOnnx", "runtime:localModule", "runtime:prepareHubTraining", "runtime:prepareModuleTraining",
                    "runtime:preparePython", "runtime:startPython", "runtime:savePythonResults"].includes(methodName) ? undefined : setTimeout(() => {
                    if (pendingRequests.delete(requestId))
                        reject(new Error("The desktop action timed out."));
                }, 120000);
                pendingRequests.set(requestId, { resolve, reject, timer });
                try {
                    window.chrome.webview.postMessage(message);
                } catch {
                    clearTimeout(timer);
                    pendingRequests.delete(requestId);
                    reject(new Error("The desktop action could not be sent."));
                }
            });
        },
        emit(eventName, payload) {
            if (typeof eventName !== "string" || !eventName) {
                throw new Error("Event name must be a non-empty string.");
            }

            window.chrome.webview.postMessage({
                type: "event",
                name: eventName,
                payload: payload ?? null
            });
        },
        on(eventName, handler) {
            addHandler(eventName, handler);
        },
        off(eventName, handler) {
            removeHandler(eventName, handler);
        }
    };

    window.DesktopBridge = bridge;

    window.chrome.webview.addEventListener("message", (event) => {
        const message = event.data;
        if (!message || typeof message !== "object") {
            return;
        }

        if (message.type === "event-dispatch") {
            const customEvent = new CustomEvent(`desktop-bridge:${message.name}`, {
                detail: message.payload ?? null
            });
            document.dispatchEvent(customEvent);
            return;
        }

        if (message.type === "methodResponse") {
            const { requestId } = message;
            if (!requestId || !pendingRequests.has(requestId)) {
                return;
            }

            const entry = pendingRequests.get(requestId);
            pendingRequests.delete(requestId);
            clearTimeout(entry.timer);

            if (message.status === "success") {
                entry.resolve(message.payload ?? null);
            } else {
                const error = new Error(message.errorMessage ?? "Desktop bridge method failed.");
                error.name = message.errorName ?? "DesktopBridgeError";
                entry.reject(error);
            }
        }
    });
})();
""";

        private sealed record BridgeOutboundMessage(string Type, string Name, object? Payload);

        private sealed record BridgeMethodResponse(
            string Type,
            string RequestId,
            string Status,
            JsonNode? Payload,
            string? ErrorName,
            string? ErrorMessage);
    }
}
