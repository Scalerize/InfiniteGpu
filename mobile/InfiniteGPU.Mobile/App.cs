using AndroidSpecific = Microsoft.Maui.Controls.PlatformConfiguration.AndroidSpecific;

namespace InfiniteGPU.Mobile;

public sealed class App : Application
{
    protected override Window CreateWindow(IActivationState? activationState)
    {
#if DEVICE_DIAGNOSTICS
        return new Window(new Diagnostics.DiagnosticPage());
#else
        UserAppTheme = Bridge.WebAppearance.PreferredTheme;
        var page = new ClientPage();
        var window = new Window(page);
        AndroidSpecific.Application.SetWindowSoftInputModeAdjust(window, AndroidSpecific.WindowSoftInputModeAdjust.Resize);
        window.Activated += (_, _) => page.SetForeground(true);
        window.Deactivated += (_, _) => page.SetForeground(false);
        window.Stopped += (_, _) => page.SetForeground(false);
        window.Resumed += (_, _) => page.View.Resume();
        window.Destroying += (_, _) => page.View.Disconnect();
        return window;
#endif
    }

#if !DEVICE_DIAGNOSTICS
    private sealed class ClientPage : ContentPage
    {
        public Bridge.AndroidBridgeView View { get; } = Bridge.AndroidBridgeView.CreateConfigured();
#if MOBILE_ISOLATED
        private readonly Isolated.ProofPanel _proof;
#endif

        public ClientPage()
        {
            SafeAreaEdges = SafeAreaEdges.All;
            // Match the native loading surface and transparent system-bar insets to the web background.
            this.SetAppThemeColor(BackgroundColorProperty,
                Color.FromArgb(Bridge.WebAppearance.Light), Color.FromArgb(Bridge.WebAppearance.Dark));
            var viewport = new Bridge.KeyboardViewport(View);
#if MOBILE_ISOLATED
            // Opening the login page is an explicit action. The local proof never attaches a WebView or a session.
            Content = _proof = new Isolated.ProofPanel(() => Content = viewport);
#else
            Content = viewport;
#endif
        }

        public void SetForeground(bool visible)
        {
#if MOBILE_ISOLATED
            if (!visible) _proof.Suspend();
#endif
            View.SetForeground(visible);
        }

        protected override bool OnBackButtonPressed() => View.TryGoBack() || base.OnBackButtonPressed();
    }
#endif
}
