using AndroidX.Core.View;
using NativeView = Android.Views.View;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Keep fixed WebView controls within the part of an edge-to-edge window above the keyboard.</summary>
internal sealed class KeyboardViewport : Grid
{
    private readonly int[] _position = new int[2];
    private NativeView? _container;

    internal KeyboardViewport(AndroidBridgeView browser)
    {
        SafeAreaEdges = SafeAreaEdges.None;
        Children.Add(browser);
        var loading = new Grid { InputTransparent = true, BindingContext = browser };
        loading.SetAppThemeColor(BackgroundColorProperty,
            Color.FromArgb(WebAppearance.Light), Color.FromArgb(WebAppearance.Dark));
        loading.SetBinding(IsVisibleProperty, nameof(AndroidBridgeView.ShowLoading));
        var indicator = new ActivityIndicator { HorizontalOptions = LayoutOptions.Center, VerticalOptions = LayoutOptions.Center };
        indicator.SetAppThemeColor(ActivityIndicator.ColorProperty, Color.FromArgb("#4338ca"), Color.FromArgb("#a5b4fc"));
        indicator.SetBinding(ActivityIndicator.IsRunningProperty, nameof(AndroidBridgeView.ShowLoading));
        SemanticProperties.SetDescription(indicator, "Loading InfiniteGPU");
        loading.Children.Add(indicator);
        Children.Add(loading);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object? sender, EventArgs args)
    {
        if (_container != null || Handler?.PlatformView is not NativeView container ||
            container.ViewTreeObserver is not { IsAlive: true } observer) return;
        _container = container;
        observer.GlobalLayout += Update;
        Update(sender, args);
    }

    private void OnUnloaded(object? sender, EventArgs args)
    {
        if (_container?.ViewTreeObserver is { IsAlive: true } observer) observer.GlobalLayout -= Update;
        _container = null;
    }

    private void Update(object? sender, EventArgs args)
    {
        if (_container is not { Height: > 0 } view || view.RootView is not { Height: > 0 } root ||
            view.Resources?.DisplayMetrics is not { Density: > 0 } display) return;

        // The parent page already handles system bars and can itself shrink on older Android versions.
        // Measure the outer grid and pad only the remaining overlap. The grid's size is independent
        // of this padding, so opening the IME cannot create a measure / resize feedback loop.
        int ime = ViewCompat.GetRootWindowInsets(root)?.GetInsets(WindowInsetsCompat.Type.Ime())?.Bottom ?? 0;
        view.GetLocationInWindow(_position);
        int overlap = ime > 0 ? Math.Clamp(_position[1] + view.Height - (root.Height - ime), 0, view.Height) : 0;
        double bottom = overlap / (double)display.Density;
        if (Padding.Bottom != bottom) Padding = new Thickness(0, 0, 0, bottom);
    }
}
