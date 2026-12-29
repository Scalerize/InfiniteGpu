using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Storage;

namespace InfiniteGPU.Mobile.Bridge;

internal static class WebAppearance
{
    // Shared by AuthLayout and ProtectedAppShell in the web client (slate-100 and slate-950).
    internal const string Light = "#f1f5f9";
    internal const string Dark = "#020617";
    private const string ThemePreference = "WebTheme";

    internal static AppTheme PreferredTheme => Preferences.Default.Get(ThemePreference, "") switch
    {
        "light" => AppTheme.Light,
        "dark" => AppTheme.Dark,
        _ => AppTheme.Unspecified
    };

    internal static string PreferredClass => PreferredTheme switch
    {
        AppTheme.Light => "light",
        AppTheme.Dark => "dark",
        _ => ""
    };

    internal static void ApplyTheme(bool isDark, bool followSystem)
    {
        Preferences.Default.Set(ThemePreference, followSystem ? "" : isDark ? "dark" : "light");
        if (Application.Current is { } app) app.UserAppTheme = PreferredTheme;
    }

    internal const string DocumentStyle = $$"""
        :root { color-scheme: light; background: {{Light}}; }
        @media (prefers-color-scheme: dark) {
          :root { color-scheme: dark; background: {{Dark}}; }
        }
        :root.light { color-scheme: light; background: {{Light}}; }
        :root.dark { color-scheme: dark; background: {{Dark}}; }
        """;
}
