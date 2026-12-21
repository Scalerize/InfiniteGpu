using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Shared.Services;

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string textBody, string? htmlBody = null, CancellationToken cancellationToken = default);
}

public sealed class MailgunOptions
{
    public string Domain { get; set; } = string.Empty;
    public string ApiKey { get; set; } = string.Empty;
    public string BaseUrl { get; set; } = "https://api.mailgun.net/v3";
    public string From { get; set; } = string.Empty;
}

public sealed class MailgunEmailSender : IEmailSender
{
    private readonly HttpClient _httpClient;
    private readonly MailgunOptions _options;
    private readonly ILogger<MailgunEmailSender> _logger;

    public MailgunEmailSender(
        HttpClient httpClient,
        IOptions<MailgunOptions> options,
        ILogger<MailgunEmailSender> logger)
    {
        _httpClient = httpClient;
        _logger = logger;
        _options = options.Value;

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException("Mailgun API key is not configured.");
        }

        if (Uri.CheckHostName(_options.Domain) != UriHostNameType.Dns)
        {
            throw new InvalidOperationException("Mailgun:Domain must be a DNS name.");
        }
    }

    public async Task SendAsync(string to, string subject, string textBody, string? htmlBody = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(to))
        {
            throw new ArgumentNullException(nameof(to));
        }

        var requestUri = BuildRequestUri();
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);

        var keyValues = new List<KeyValuePair<string, string>>
        {
            new("from", string.IsNullOrWhiteSpace(_options.From) ? $"postmaster@{_options.Domain}" : _options.From),
            new("to", to),
            new("subject", subject),
            new("text", textBody)
        };

        if (!string.IsNullOrWhiteSpace(htmlBody))
        {
            keyValues.Add(new KeyValuePair<string, string>("html", htmlBody));
        }

        request.Content = new FormUrlEncodedContent(keyValues);
        request.Headers.Authorization = BuildAuthorizationHeader();

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError(new EventId(7321, "MailgunRejected"), "Email delivery failed with HTTP {StatusCode}",
                (int)response.StatusCode);
            response.EnsureSuccessStatusCode();
        }
    }

    private string BuildRequestUri()
    {
        if (!Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.Host is not ("api.mailgun.net" or "api.eu.mailgun.net") || !url.IsDefaultPort ||
            url.UserInfo.Length != 0 || !url.IsWellFormedOriginalString() || url.AbsolutePath.TrimEnd('/') != "/v3" ||
            url.Query.Length != 0 || url.Fragment.Length != 0)
            throw new InvalidOperationException("Mailgun:BaseUrl must target the Mailgun HTTPS API.");

        return $"https://{url.Host}/v3/{_options.Domain}/messages";
    }

    private AuthenticationHeaderValue BuildAuthorizationHeader()
    {
        var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes($"api:{_options.ApiKey}"));
        return new AuthenticationHeaderValue("Basic", credentials);
    }
}
