namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal sealed class AppServiceIngressOptions
{
    public string AppServiceHost { get; set; } = "";
    public string[] KnownProxies { get; set; } = [];
    public int ProbeTimeoutSeconds { get; set; } = 10;
    public int RefreshSeconds { get; set; } = 300;
    public int TrustSeconds { get; set; } = 900;

    // One instance, one explicitly approved Azure-issued hostname. Never derive the destination
    // from a Host header, a custom domain, a forwarded address or the first incoming connection.
    internal static AppServiceIngressOptions Load(IConfiguration config)
    {
        var settings = config.GetSection("Proxy").Get<AppServiceIngressOptions>() ?? new();
        string host = settings.AppServiceHost;
        if (string.IsNullOrEmpty(host)) return settings;
        if (settings.KnownProxies.Length != 0)
            throw new InvalidDataException("Configure either Proxy:AppServiceHost or Proxy:KnownProxies.");
        if (!IsAzureName(host) || string.IsNullOrWhiteSpace(config["WEBSITE_INSTANCE_ID"]) ||
            !(host.Equals(config["WEBSITE_DEFAULT_HOSTNAME"], StringComparison.OrdinalIgnoreCase) ||
              host.Equals(config["WEBSITE_HOSTNAME"], StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Proxy:AppServiceHost must be the exact App Service hostname of the current instance.");
        if (settings.ProbeTimeoutSeconds is < 2 or > 30 || settings.RefreshSeconds is < 60 or > 300 ||
            settings.TrustSeconds < settings.RefreshSeconds * 2 || settings.TrustSeconds > 1800)
            throw new InvalidDataException("Check Proxy:ProbeTimeoutSeconds, Proxy:RefreshSeconds and Proxy:TrustSeconds.");
        return settings;
    }

    private static bool IsAzureName(string value)
    {
        const string suffix = ".azurewebsites.net";
        if (!value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || value.Length > 253) return false;
        string[] labels = value[..^suffix.Length].Split('.');
        return labels.Length is 1 or 2 && labels.All(label => label.Length is > 0 and <= 63 &&
            char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1]) &&
            label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) &&
            (labels.Length != 2 || !labels[1].Equals("scm", StringComparison.OrdinalIgnoreCase));
    }
}
