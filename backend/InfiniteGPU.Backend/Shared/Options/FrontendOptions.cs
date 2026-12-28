namespace InfiniteGPU.Backend.Shared.Options;

public sealed class FrontendOptions
{
    internal const string AndroidOrigin = "https://appassets.androidplatform.net";

    public string PasswordResetUrl { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = string.Empty;
    public string[] NetworkStatsOrigins { get; set; } = [];
    public string[] AllowedOrigins { get; set; } = Array.Empty<string>();
}
