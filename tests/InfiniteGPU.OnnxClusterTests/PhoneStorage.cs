using System.Net.Http.Json;
using InfiniteGPU.MobileProvider;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>Represent the private Azurite endpoint as a storage ticket for the phone client.
/// No request or credential is sent to the placeholder name. LocalHttp enforces both loopback ports.</summary>
internal sealed class PhoneStorage(int port, LocalHttp local) : DelegatingHandler(local)
{
    internal const string Name = "phone-storage.invalid";

    private Uri Ticket(Uri uri)
    {
        if (uri is not { IsAbsoluteUri: true, Host: "127.0.0.1", Scheme: "http", UserInfo.Length: 0, Fragment.Length: 0 }
            || uri.Port != port) throw new InvalidDataException("Expected a loopback storage address.");
        return new UriBuilder(uri) { Scheme = "https", Host = Name, Port = -1 }.Uri;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri!;
        if (uri is { Scheme: "https", Host: Name, IsDefaultPort: true, UserInfo.Length: 0, Fragment.Length: 0 })
        {
            if (request.Headers.Authorization != null) throw new InvalidDataException("Credential sent to storage.");
            request.RequestUri = new UriBuilder(uri) { Scheme = "http", Host = "127.0.0.1", Port = port }.Uri;
            try { return await base.SendAsync(request, ct); }
            finally { request.RequestUri = uri; }
        }

        var response = await base.SendAsync(request, ct);
        try
        {
            if (response.Headers.Location is { } location)
                response.Headers.Location = Ticket(location);
            if (response.IsSuccessStatusCode && uri.AbsolutePath == "/api/tasks/upload-url")
            {
                using var content = response.Content;
                var ticket = await MobileArtifacts.ReadTicketAsync(content, ct) ?? throw new InvalidDataException();
                response.Content = JsonContent.Create(ticket with { UploadUri = Ticket(ticket.UploadUri) },
                    ProviderJson.Default.UploadTicket);
            }
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
