using System.Reflection;
using Android.Webkit;
using AndroidX.WebKit;
using InfiniteGPU.ClientBridge;
using NativeWebView = Android.Webkit.WebView;

#if MOBILE_ONLINE
[assembly: Android.App.UsesPermission(Android.Manifest.Permission.Internet)]
[assembly: Android.App.UsesPermission(Android.Manifest.Permission.AccessNetworkState)]
#endif

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>The native host owns account resources and implements only the adapters it advertises.</summary>
public interface IAndroidBridgeHost : IAccountResources
{
    MobileFeatures Features { get; }
    Task<System.Text.Json.JsonElement?> InvokeAsync(BridgeCall call, CancellationToken ct);
}

/// <summary>Embedded React client. The parameterless preview never touches the account vault or network.</summary>
public sealed class AndroidBridgeView : Microsoft.Maui.Controls.WebView
{
    public static readonly BindableProperty ShowLoadingProperty =
        BindableProperty.Create(nameof(ShowLoading), typeof(bool), typeof(AndroidBridgeView), true);

    public bool ShowLoading
    {
        get => (bool)GetValue(ShowLoadingProperty);
        private set => SetValue(ShowLoadingProperty, value);
    }

    private readonly AndroidBridgeSession _session;
    private NativeWebView? _native;
    private LocalClient? _client;
    private bool _disconnected;
#if MOBILE_ONLINE
    private MainActivity? _activity;
#endif

    public AndroidBridgeView() : this(new AndroidBridgeSession(null, null)) { }

    public static AndroidBridgeView CreateConfigured(IAndroidBridgeHost? host = null)
    {
        var values = typeof(AndroidBridgeView).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>();
        string? Read(string key) => values.SingleOrDefault(a => a.Key == key)?.Value;
        var origin = ClientEndpoint.Resolve(Read("MobileProfile") ?? "Offline", Read("MobileApiOrigin"));
        return new AndroidBridgeView(new AndroidBridgeSession(origin, host));
    }

    private AndroidBridgeView(AndroidBridgeSession session)
    {
        _session = session;
        this.SetAppThemeColor(BackgroundColorProperty, Color.FromArgb(WebAppearance.Light), Color.FromArgb(WebAppearance.Dark));
        HandlerChanged += (_, _) => Attach();
        HandlerChanging += (_, _) => Detach();
    }

    private void Attach()
    {
        if (_disconnected || Handler?.PlatformView is not NativeWebView view || _native == view) return;
        _native = view;
        ShowLoading = true;
        var settings = view.Settings;
        settings.AllowFileAccess = false;
        settings.AllowContentAccess = false;
        settings.JavaScriptCanOpenWindowsAutomatically = false;
        settings.SetSupportMultipleWindows(false);
        settings.MixedContentMode = MixedContentHandling.NeverAllow;
        settings.CacheMode = CacheModes.NoCache;
        settings.DomStorageEnabled = true;
        CookieManager.Instance?.SetAcceptThirdPartyCookies(view, false);
        view.SetWebChromeClient(new WebChromeClient());

        if (!WebViewFeature.IsFeatureSupported(WebViewFeature.WebMessageListener))
        {
            settings.JavaScriptEnabled = false;
            view.LoadData("<p>Update Android System WebView to open InfiniteGPU.</p>", "text/html", "utf-8");
            ShowLoading = false;
            return;
        }

        settings.JavaScriptEnabled = true;
        _client = new LocalClient(_session, view.Context!.Assets!, loading =>
        {
            if (_native == view) ShowLoading = loading;
        });
#if MOBILE_ONLINE
        if (!_session.Offline)
        {
            view.SetWebChromeClient(new DocumentChromeClient(_session, _client));
            WebViewCompat.AddWebMessageListener(view, LocalClient.ActivityChannel, [LocalClient.Origin], _client);
            _activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity as MainActivity;
            if (_activity != null) _activity.UserInput += _session.Interact;
        }
#endif
        _session.PublishDownload = _client.DownloadProgress;
        view.SetWebViewClient(_client);
        WebViewCompat.AddWebMessageListener(view, LocalClient.Channel, [LocalClient.Origin], _client);
        view.LoadUrl(LocalClient.Origin + "/");
    }

    public bool TryGoBack()
    {
        if (_native?.CanGoBack() != true) return false;
        _native.GoBack();
        return true;
    }

    internal void SetForeground(bool visible) => _session.SetForeground(visible);

    public void Resume() => Notify("app:resume");

    public bool Notify(string eventName, System.Text.Json.JsonElement? value = null) =>
        _client?.Notify(eventName, value) == true;

    public Task RevokeAsync(string rejectedToken) => _session.RevokeAsync(rejectedToken);

    private void Detach()
    {
        if (_native is not { } native) return;
        _native = null;
        if (_client is not { } client) return;
        _client = null;
        _session.PublishDownload = null;
#if MOBILE_ONLINE
        if (_activity != null) _activity.UserInput -= _session.Interact;
        _activity = null;
        if (!_session.Offline) WebViewCompat.RemoveWebMessageListener(native, LocalClient.ActivityChannel);
#endif
        client.CloseDocument();
        native.SetWebChromeClient(new WebChromeClient());
        native.StopLoading();
        WebViewCompat.RemoveWebMessageListener(native, LocalClient.Channel);
        native.SetWebViewClient(new WebViewClient());
        client.Dispose();
    }

    public void Disconnect()
    {
        if (_disconnected) return;
        _disconnected = true;
        Detach();
        _ = _session.StopAsync();
    }
}
