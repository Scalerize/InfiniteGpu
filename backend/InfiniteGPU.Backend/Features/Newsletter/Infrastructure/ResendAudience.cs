using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Backend.Features.Newsletter.Application;
using Microsoft.Extensions.Options;
using static InfiniteGPU.Backend.Features.Newsletter.Application.EnrollmentOutcome;

namespace InfiniteGPU.Backend.Features.Newsletter.Infrastructure;

// Serialize concurrent lookups and writes for the same address without retaining addresses.
internal sealed class EnrollmentLocks : IDisposable
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal SemaphoreSlim For(string email) => _locks[StringComparer.OrdinalIgnoreCase.GetHashCode(email) & 15];

    public void Dispose()
    {
        foreach (var gate in _locks) gate.Dispose();
    }
}

internal sealed class ResendAudience(HttpClient http, IOptions<NewsletterOptions> options, EnrollmentLocks locks,
    ILogger<ResendAudience> logger) : INewsletterAudience
{
    private sealed record Contact(Guid Id, [property: JsonRequired] bool Unsubscribed);
    private sealed record Receipt(Guid Id);
    private sealed record ApiError(string? Name);
    private sealed record Segment(Guid Id);
    private sealed record Create(string Email, bool Unsubscribed, Segment[] Segments);
    private sealed record Preferences(bool Unsubscribed);

    public async Task<EnrollmentResult> JoinAsync(string email, bool optIn, Guid? initialContact, CancellationToken ct)
    {
        if (!options.Value.Enabled || options.Value.SegmentId is not { } segment) return new(Unavailable);
        var started = Stopwatch.GetTimestamp();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));
        var gate = locks.For(email);
        var entered = false;
        int? status = null;
        var requests = 0;
        var outcome = "Failed";
        try
        {
            await gate.WaitAsync(limit.Token);
            entered = true;
            var result = await JoinCoreAsync(limit.Token);
            outcome = result.Outcome.ToString();
            return result;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            outcome = "Timeout";
            return new(Unavailable);
        }
        catch (OperationCanceledException)
        {
            outcome = "Canceled";
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or NotSupportedException)
        {
            outcome = ex.GetType().Name;
            return new(Unavailable);
        }
        finally
        {
            if (entered) gate.Release();
            var level = outcome is nameof(Accepted) or nameof(CreatedSuppressed) or nameof(PreviouslyUnsubscribed)
                or nameof(Invalid) or "Canceled" ? LogLevel.Information : LogLevel.Warning;
            logger.Log(level, new EventId(4610, "AudienceEnrollment"),
                "Resend contact enrollment ended with {Outcome} ({StatusCode}) in {ElapsedMs} ms after {RequestCount} HTTP requests",
                outcome, status, Stopwatch.GetElapsedTime(started).TotalMilliseconds, requests);
        }

        async Task<HttpResponseMessage> SendAsync(HttpMethod method, string target, HttpContent? payload, CancellationToken token)
        {
            using var request = new HttpRequestMessage(method, target) { Content = payload };
            requests++;
            status = null;
            var response = await http.SendAsync(request, token);
            status = (int)response.StatusCode;
            return response;
        }

        async Task<EnrollmentResult> JoinCoreAsync(CancellationToken token)
        {
            // POST /contacts can change a pre-existing global unsubscribe. Only create on
            // an explicit contact-not-found response, never following an ambiguous failure.
            using var find = await SendAsync(HttpMethod.Get, $"contacts/{Uri.EscapeDataString(email)}", null, token);
            if (find.StatusCode == HttpStatusCode.NotFound)
            {
                if ((await find.Content.ReadFromJsonAsync<ApiError>(token))?.Name != "not_found") return new(Unavailable);
                if (initialContact.HasValue) return new(PreviouslyUnsubscribed);
                var payload = JsonContent.Create(new Create(email, !optIn, [new(segment)]));
                using var create = await SendAsync(HttpMethod.Post, "contacts", payload, token);
                if (!create.IsSuccessStatusCode) return Failure(create.StatusCode);
                var receipt = await create.Content.ReadFromJsonAsync<Receipt>(token);
                if (receipt == null || receipt.Id == Guid.Empty) return new(Unavailable);
                return optIn ? new(Accepted) : new(CreatedSuppressed, receipt.Id);
            }

            if (!find.IsSuccessStatusCode) return Failure(find.StatusCode);
            var contact = await find.Content.ReadFromJsonAsync<Contact>(token);
            if (contact == null || contact.Id == Guid.Empty) return new(Unavailable);
            if (initialContact.HasValue && contact.Id != initialContact) return new(PreviouslyUnsubscribed);
            if (contact.Unsubscribed)
            {
                if (!optIn || initialContact != contact.Id) return new(PreviouslyUnsubscribed, contact.Id);
                using var confirm = await SendAsync(HttpMethod.Patch, $"contacts/{contact.Id}",
                    JsonContent.Create(new Preferences(false)), token);
                return await VerifyAsync(confirm, contact.Id, token);
            }

            // Do not change any preferences when registration did not request updates.
            if (!optIn) return new(Accepted);
            using var add = await SendAsync(HttpMethod.Post, $"contacts/{contact.Id}/segments/{segment}", null, token);
            return await VerifyAsync(add, contact.Id, token);
        }
    }

    private static async Task<EnrollmentResult> VerifyAsync(HttpResponseMessage response, Guid id, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode) return Failure(response.StatusCode);
        var receipt = await response.Content.ReadFromJsonAsync<Receipt>(ct);
        return new(receipt?.Id == id ? Accepted : Unavailable);
    }

    private static EnrollmentResult Failure(HttpStatusCode code) => new(code switch
    {
        HttpStatusCode.TooManyRequests => Busy,
        HttpStatusCode.UnprocessableEntity => Invalid,
        _ => Unavailable
    });
}
