using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Shared.Services;

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string textBody, string? htmlBody = null, CancellationToken cancellationToken = default);
}

public sealed class ResendEmailOptions
{
    public string ApiKey { get; set; } = string.Empty;
    public string From { get; set; } = string.Empty;
}

public sealed class ResendEmailSender(
    HttpClient httpClient, IOptions<ResendEmailOptions> options, ILogger<ResendEmailSender> logger) : IEmailSender
{
    private sealed record Email(
        string From, string[] To, string Subject, string Text,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Html);

    public async Task SendAsync(string to, string subject, string textBody, string? htmlBody = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        var settings = options.Value;
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Resend:ApiKey is required to send email.");
        if (!MailAddress.TryCreate(settings.From, out _))
            throw new InvalidOperationException("Resend:From must be a sender address on a verified domain.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
        {
            Content = JsonContent.Create(new Email(settings.From, [to], subject, textBody,
                string.IsNullOrWhiteSpace(htmlBody) ? null : htmlBody))
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey.Trim());
        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogError(new EventId(7321, "ResendRejected"), "Resend email delivery failed with HTTP {StatusCode}",
                (int)response.StatusCode);
            response.EnsureSuccessStatusCode();
        }
    }
}
