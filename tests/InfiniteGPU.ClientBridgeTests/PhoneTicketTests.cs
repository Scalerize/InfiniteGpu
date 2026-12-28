using System.Net;
using System.Text;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;

internal static class PhoneTicketTests
{
    internal static async Task RunAsync()
    {
        await CheckDownloadBoundaryAsync();
        const int maximum = 32 << 10;
        const string ticket = """
            {"blobUri":"test","uploadUri":"https://storage.invalid/test","expiresAtUtc":"2030-01-01T00:00:00Z"}
            """;
        using var valid = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(ticket.PadRight(maximum))));
        valid.Headers.ContentLength = null;
        if ((await MobileArtifacts.ReadTicketAsync(valid, default))?.BlobUri != "test")
            throw new InvalidDataException("A valid bounded ticket failed.");
        foreach (var size in new long?[] { null, 1, maximum + 1 })
        {
            using var invalid = new StreamContent(new MemoryStream(Encoding.UTF8.GetBytes(ticket.PadRight(maximum + 1))));
            invalid.Headers.ContentLength = size;
            try { await MobileArtifacts.ReadTicketAsync(invalid, default); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("An oversized upload ticket was accepted.");
        }
    }

    private static async Task CheckDownloadBoundaryAsync()
    {
        const string storage = "storage.unit.test";
        var address = new ArtifactAddress(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Output, "result", "npy");
        using var remote = new DownloadHost();
        using var http = new HttpClient(remote) { BaseAddress = new Uri("https://unit.test") };
        var artifacts = new MobileArtifacts(http, "synthetic", storage);
        foreach (string invalid in new[]
        {
            "http://storage.unit.test/data", "https://storage.unit.test:8443/data",
            "https://storage.unit.test.invalid/data", "https://other@storage.unit.test/data",
            "https://storage.unit.test/data#fragment", "/relative"
        })
        {
            remote.Destination = new Uri(invalid, UriKind.RelativeOrAbsolute);
            await RejectAsync<InvalidDataException>(() => artifacts.DownloadAsync(address, 4, default));
        }
        if (remote.Transfers != 0) throw new InvalidDataException("Untrusted storage request issued.");
        remote.Destination = new Uri("https://storage.unit.test/data?ticket=synthetic");
        if (!(await artifacts.DownloadAsync(address, 4, default)).AsSpan().SequenceEqual(DownloadHost.Data))
            throw new InvalidDataException("Wrong download.");
        foreach (int length in new[] { 0, 3, 5 })
        {
            remote.Length = length;
            Task Save() => artifacts.CopyAsync(address, Stream.Null, 8, (_, _) => { }, default);
            Task Read() => artifacts.DownloadAsync(address, 8, default);
            if (length == 5)
            {
                await RejectAsync<EndOfStreamException>(Save);
                await RejectAsync<EndOfStreamException>(Read);
            }
            else
            {
                await RejectAsync<InvalidDataException>(Save);
                await RejectAsync<InvalidDataException>(Read);
            }
        }
        Console.WriteLine("PASS no credential forwarding, untrusted ticket targets rejected and exact lengths required for save and compute.");
    }

    private static async Task RejectAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidDataException("Invalid storage transfer accepted.");
    }

    private sealed class DownloadHost : HttpMessageHandler
    {
        internal static readonly byte[] Data = [1, 2, 3, 4];
        internal Uri? Destination;
        internal int Length = Data.Length;
        internal int Transfers;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.RequestUri?.Host == "unit.test")
            {
                if (request.Headers.Authorization?.ToString() != "Bearer synthetic")
                    throw new InvalidOperationException("Missing session on the API.");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
                {
                    RequestMessage = request, Headers = { Location = Destination }
                });
            }
            Transfers++;
            if (request.RequestUri != Destination || request.Headers.Authorization != null || request.Headers.Contains("Cookie"))
                throw new InvalidOperationException("A storage request retained API credentials.");
            var content = new ByteArrayContent(Data);
            content.Headers.ContentLength = Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content });
        }
    }
}
