using System.ComponentModel.DataAnnotations;

namespace InfiniteGPU.Backend.Features.Auth.Recaptcha;

internal sealed class RecaptchaOptions
{
    internal const string Section = "Recaptcha";
    public bool Enabled { get; set; }
    public string? SiteKey { get; set; }
    public string? SecretKey { get; set; }
    public string? Hostname { get; set; }
    [Range(0.0, 1.0)] public double MinimumScore { get; set; } = 0.5;
    [Range(1, 15)] public int TimeoutSeconds { get; set; } = 5;

    internal bool Valid()
    {
        if (!Enabled) return string.IsNullOrEmpty(SiteKey) && string.IsNullOrEmpty(SecretKey);
        return ValidKey(SiteKey) && ValidKey(SecretKey) && SiteKey != SecretKey &&
            double.IsFinite(MinimumScore) && Hostname is { Length: > 0 and <= 253 } &&
            !Hostname.EndsWith('.') && Hostname.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.') &&
            Uri.CheckHostName(Hostname) == UriHostNameType.Dns;
    }

    private static bool ValidKey(string? value) => value is { Length: >= 20 and <= 256 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}

internal enum RecaptchaAction { Login, Register }

internal enum RecaptchaDecision { Reject, Unavailable, Allow }
