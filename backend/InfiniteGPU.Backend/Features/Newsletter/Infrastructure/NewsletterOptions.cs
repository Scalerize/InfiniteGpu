namespace InfiniteGPU.Backend.Features.Newsletter.Infrastructure;

internal sealed class NewsletterOptions
{
    public string ApiKey { get; set; } = "";
    public Guid? SegmentId { get; set; }
    public int TimeoutSeconds { get; set; } = 8;
    public int PollSeconds { get; set; } = 120;
    public int RequestsPerMinute { get; set; } = 5;

    public bool Enabled => !string.IsNullOrEmpty(ApiKey) && SegmentId is { } id && id != Guid.Empty;

    internal bool IsValid() =>
        TimeoutSeconds is >= 1 and <= 30
        && PollSeconds is >= 1 and <= 3600
        && RequestsPerMinute is >= 1 and <= 120
        && ((string.IsNullOrEmpty(ApiKey) && SegmentId == null)
            || (Enabled && ApiKey.StartsWith("re_", StringComparison.Ordinal)
                && ApiKey.Length is > 3 and <= 256
                && ApiKey.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')));
}
