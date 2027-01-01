using InfiniteGPU.ClientBridge;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private CancellationTokenSource? _toolLifetime;
    private NativeTools? _tools;
    private string? _toolToken;

    private void RegisterToolMethods()
    {
        _webViewBridge.RegisterMethod("tools:list", data => HandleToolAsync("tools:list", data));
        _webViewBridge.RegisterMethod("tools:manage", data => HandleToolAsync("tools:manage", data));
        _webViewBridge.RegisterMethod("tools:search", data => HandleToolAsync("tools:search", data));
        _webViewBridge.RegisterMethod("tools:run", data => HandleToolAsync("tools:run", data));
        _webViewBridge.RegisterMethod("tools:cancel", data => HandleToolAsync("tools:cancel", data));
    }

    private void ResetToolSession(string? token)
    {
        if (token != null && _toolToken == token) return;
        _tools?.SetForeground(false);
        _tools = null;
        _toolLifetime?.Cancel();
        _toolLifetime?.Dispose();
        _toolToken = token;
        _toolLifetime = string.IsNullOrEmpty(token) ? null : new CancellationTokenSource();
    }

    private async Task<JsonNode?> HandleToolAsync(string name, JsonNode? data)
    {
        if (!DispatcherQueue.HasThreadAccess || _isShuttingDown || _appWindow?.IsVisible != true ||
            _toolLifetime == null || _toolToken == null || data is not JsonObject ||
            data.Deserialize(BridgeJson.Default.ToolCommand) is not { } command)
            throw new BridgeException(BridgeError.InvalidMessage);
        var ct = _toolLifetime.Token;
        if (_tools == null)
        {
            // Authenticate lazily. Workers and the provider sharing state are unrelated.
            using var verifier = new SessionVerifier(Constants.Constants.BackendBaseUri, allowLoopbackDevelopment: true);
            string? verified = await verifier.AccountAsync(_toolToken, ct);
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(verified) || _appWindow?.IsVisible != true) throw new BridgeException(BridgeError.Disconnected);
            _tools ??= new NativeTools(Constants.Constants.BackendBaseUri.AbsoluteUri, verified, new WindowsVault(this),
                new WindowsJavaScript());
        }
        var result = await _tools.InvokeAsync(name, command, ct);
        ct.ThrowIfCancellationRequested();
        return JsonNode.Parse(result.GetRawText());
    }

    private sealed class WindowsVault(MainWindow window) : IToolVault
    {
        private static string PathFor(string key) => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Constants.Constants.ProfileDirectory,
            "Tools", key + ".bin");

        public async Task<string?> ReadAsync(string key, CancellationToken ct)
        {
            string path = PathFor(key);
            if (!File.Exists(path)) return null;
            if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException();
            byte[] data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            byte[] clear = ProtectedData.Unprotect(data, Encoding.UTF8.GetBytes(key), DataProtectionScope.CurrentUser);
            try { return Encoding.UTF8.GetString(clear); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }

        public async Task WriteAsync(string key, string value, CancellationToken ct)
        {
            string path = PathFor(key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + "." + Guid.NewGuid().ToString("N");
            byte[] clear = Encoding.UTF8.GetBytes(value);
            try
            {
                byte[] encrypted = ProtectedData.Protect(clear, Encoding.UTF8.GetBytes(key), DataProtectionScope.CurrentUser);
                await File.WriteAllBytesAsync(temporary, encrypted, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
                File.Delete(temporary);
            }
        }

        public Task<string?> PromptAsync(string title, string message, bool password, CancellationToken ct)
        {
            var pending = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!window.DispatcherQueue.TryEnqueue(async () =>
            {
                if (ct.IsCancellationRequested || window._isShuttingDown ||
                    Interlocked.Exchange(ref window._consentOpen, 1) != 0)
                {
                    pending.TrySetCanceled();
                    return;
                }
                try
                {
                    var secret = new PasswordBox { PasswordRevealMode = PasswordRevealMode.Hidden };
                    var field = new TextBox { IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
                    var body = new StackPanel { Spacing = 12 };
                    body.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
                    body.Children.Add(password ? secret : field);
                    var dialog = new ContentDialog
                    {
                        XamlRoot = window.RootGrid.XamlRoot, Title = title, Content = body,
                        CloseButtonText = "Cancel", PrimaryButtonText = "Continue", DefaultButton = ContentDialogButton.Close
                    };
                    var choice = await dialog.ShowAsync().AsTask(ct);
                    pending.TrySetResult(choice == ContentDialogResult.Primary ? password ? secret.Password : field.Text : null);
                    secret.Password = "";
                }
                catch (Exception) { pending.TrySetCanceled(); }
                finally { Volatile.Write(ref window._consentOpen, 0); }
            })) pending.TrySetCanceled();
            return pending.Task.WaitAsync(ct);
        }
    }
}
