#if MOBILE_ONLINE
using Android.Content;
using Android.Provider;
using Android.Webkit;
using AndroidX.Activity.Result;
using AndroidX.Activity.Result.Contract;
using Microsoft.Maui.ApplicationModel;
using NativeUri = Android.Net.Uri;
using NativeWebView = Android.Webkit.WebView;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Single-file inputs used by Studio. No file URLs, private app providers or persistent URI permissions.</summary>
internal sealed class DocumentChromeClient(AndroidBridgeSession session, LocalClient owner) : WebChromeClient
{
    public override bool OnShowFileChooser(NativeWebView? view, IValueCallback? callback, FileChooserParams? options)
    {
        if (callback == null || options == null || (int)options.Mode != 0 ||
            Platform.CurrentActivity is not MainActivity activity ||
            session.SignedInLifetime is not { IsCancellationRequested: false } account ||
            !owner.IsCurrent(view?.Url, out var document)) return false;
        var types = (options.GetAcceptTypes() ?? []).SelectMany(a => a.Split(',')).Take(24)
            .Select(type => type.Trim().ToLowerInvariant())
            .Select(type => type.StartsWith('.') ? MimeTypeMap.Singleton?.GetMimeTypeFromExtension(type[1..]) : type)
            .ToArray();
        string[] mimes = types.Length == 0 || types.Any(t => t == null || !t.Contains('/')) ? ["*/*"] :
            types.Select(t => t!).Distinct(StringComparer.Ordinal).ToArray();
        return activity.Documents.Open(callback, document, account, mimes);
    }
}

internal sealed class AndroidDocumentPicker : Java.Lang.Object, IActivityResultCallback
{
    private sealed record Selection(IValueCallback Callback, CancellationToken Page, CancellationToken Account)
    {
        public bool Active => !Page.IsCancellationRequested && !Account.IsCancellationRequested;
    }

    private ActivityResultLauncher? _launcher;
    private Selection? _pending;

    internal void Register(MainActivity activity) =>
        _launcher = activity.RegisterForActivityResult(new ActivityResultContracts.OpenDocument(), this);

    internal bool Open(IValueCallback callback, CancellationToken page, CancellationToken account, string[] mimes)
    {
        if (_pending != null || _launcher == null) return false;
        _pending = new Selection(callback, page, account);
        try
        {
            using var types = Java.Lang.Object.FromArray(mimes);
            _launcher.Launch(types);
            return true;
        }
        catch (Exception)
        {
            _pending = null;
            return false;
        }
    }

    public async void OnActivityResult(Java.Lang.Object? result)
    {
        if (_pending is not { } current) return;
        NativeUri? selected = null;
        try
        {
            if (current.Active && result is NativeUri uri && await Task.Run(() => Allowed(uri)))
                selected = uri;
        }
        catch (Exception) { /* Refuse inaccessible, revoked, malformed or oversized selections. */ }
        if (_pending != current) return;
        _pending = null;
        Complete(current, selected);
    }

    private static bool Allowed(NativeUri uri)
    {
        var app = Android.App.Application.Context;
        if (uri.Scheme != "content" || uri.Authority is not { Length: > 0 } authority ||
            authority.Contains('@') || !DocumentsContract.IsDocumentUri(app, uri)) return false;
        using var provider = app.PackageManager?.ResolveContentProvider(authority, 0);
        if (provider?.PackageName == null || provider.PackageName == app.PackageName ||
            provider.ApplicationInfo?.Uid == Android.OS.Process.MyUid()) return false;
        using var handle = app.ContentResolver?.OpenAssetFileDescriptor(uri, "r");
        return handle?.Length is > 0 and <= (256L << 20);
    }

    private static void Complete(Selection current, NativeUri? uri)
    {
        try
        {
            using var value = uri == null || !current.Active ? null : Java.Lang.Object.FromArray(new[] { uri });
            current.Callback.OnReceiveValue(value);
        }
        catch (Exception) { /* A closed WebView cannot consume the result. */ }
    }

    internal void Close()
    {
        if (_pending is { } current) Complete(current, null);
        _pending = null;
        _launcher?.Unregister();
        _launcher = null;
    }
}
#endif
