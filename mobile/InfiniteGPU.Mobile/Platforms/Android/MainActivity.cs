using Android.App;
using Android.Content.PM;
using AndroidX.Core.View;
using MauiApplication = Microsoft.Maui.Controls.Application;

namespace InfiniteGPU.Mobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTop, ConfigurationChanges = ConfigChanges.ScreenSize |
        ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout |
        ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
public sealed class MainActivity : MauiAppCompatActivity
{
#if MOBILE_ONLINE
    internal Bridge.AndroidDocumentPicker Documents { get; } = new();
    internal event Action? UserInput;

    public override void OnUserInteraction()
    {
        UserInput?.Invoke();
        base.OnUserInteraction();
    }
#endif

#if !DEVICE_DIAGNOSTICS
    private MauiApplication? _application;

    protected override void OnCreate(Android.OS.Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
#if MOBILE_ONLINE
        Documents.Register(this);
#endif
        if (Window is not { } window || MauiApplication.Current is not { } app) return;
        WindowCompat.EnableEdgeToEdge(window);
        _application = app;
        app.RequestedThemeChanged += OnThemeChanged;
        ApplyBarContrast(app.RequestedTheme);
    }

    private void OnThemeChanged(object? sender, AppThemeChangedEventArgs args) =>
        ApplyBarContrast(args.RequestedTheme);

    private void ApplyBarContrast(AppTheme theme)
    {
        if (Window is not { } window || WindowCompat.GetInsetsController(window, window.DecorView) is not { } bars) return;
        bool light = theme != AppTheme.Dark;
        bars.AppearanceLightStatusBars = light;
        bars.AppearanceLightNavigationBars = light;
    }

    protected override void OnDestroy()
    {
        if (_application != null) _application.RequestedThemeChanged -= OnThemeChanged;
        _application = null;
#if MOBILE_ONLINE
        Documents.Close();
#endif
        base.OnDestroy();
    }
#endif
}
