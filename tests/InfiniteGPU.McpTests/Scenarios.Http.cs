using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using InfiniteGPU.Backend;
using InfiniteGPU.Backend.Features.OpenAI.Endpoints;
using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static InfiniteGPU.McpTests.Matrix;

namespace InfiniteGPU.McpTests;

internal static partial class Scenarios
{
    private const string ApiHost = "api.infinite-gpu.scalerize.fr";

    // The fast fixture replaces only the key lookup handler. The SQL scenario uses the actual scheme.
    private sealed class FixtureAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger,
        UrlEncoder encoder, Fixture fixture, RunContext run) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var auth = Request.Headers.Authorization;
            if (fixture.Revoked || auth.Count != 1 || Request.Headers.ContainsKey("X-Api-Key") ||
                auth[0] != "Bearer " + Fixture.Key && auth[0] != "Bearer " + Fixture.OtherKey)
                return Task.FromResult(AuthenticateResult.Fail("An active test key is required."));
            run.KeyId = auth[0] == "Bearer " + Fixture.Key ? Fixture.KeyId : Fixture.OtherId;
            run.TemplatesOnly = fixture.Limited;
            run.Synthetic = true;
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "test-owner")], Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(user, Scheme.Name)));
        }
    }

    private static X509Certificate2 Certificate()
    {
        using var ssl = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", ssl, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        // SChannel needs a key container for server authentication. Dispose the temporary import after each host.
        return X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
    }

    private static WebApplication Backend(Fixture stub, X509Certificate2 certificate, string? sql = null)
    {
        var builder = FullApi(sql ?? @"Server=(localdb)\MSSQLLocalDB;Database=InfiniteGPU.NoDatabase;Integrated Security=true");
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate));
            options.Listen(IPAddress.Loopback, 0);
        });
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Services.RemoveAll<IHostedService>();
        builder.Services.RemoveAll<ITaskResourceEstimator>();
        builder.Services.AddSingleton<ITaskResourceEstimator, ModelSize>();
        builder.Services.AddKeyedSingleton<HttpMessageHandler>("mcp", stub);
        builder.Logging.AddProvider(stub.Logs);
        if (sql == null)
        {
            builder.Services.AddSingleton(stub);
            builder.Services.PostConfigure<AuthenticationOptions>(options =>
                options.SchemeMap[CompletionAuthentication.SchemeName].HandlerType = typeof(FixtureAuthentication));
        }
        var api = builder.Build();
        Require(ReferenceEquals(stub, api.Services.GetRequiredKeyedService<HttpMessageHandler>("mcp")),
            "The outbound client must use the isolated test transport");
        InfiniteGpuHost.Map(api);
        return api;
    }

    private static Uri LocalAddress(WebApplication api, string scheme)
    {
        var address = api.Urls.Select(url => new Uri(url)).Single(url => url.Scheme == scheme);
        Require(address.IsLoopback, "Loopback test host required");
        return address;
    }

    private static HttpClient Client(WebApplication api, X509Certificate2 cert)
    {
        var client = new HttpClient(new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, peer, _, _) =>
                request.RequestUri?.IsLoopback == true && peer?.RawData.SequenceEqual(cert.RawData) == true
        }) { BaseAddress = LocalAddress(api, "https") };
        client.DefaultRequestHeaders.Host = ApiHost;
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        client.DefaultRequestHeaders.Add("MCP-Protocol-Version", "2025-11-25");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Fixture.Key);
        return client;
    }

    private static async Task<JsonObject> SendAsync(HttpClient http, string message, CancellationToken ct)
    {
        using var result = await http.PostAsync("/mcp", new StringContent(message, Encoding.UTF8, "application/json"), ct);
        Require(result.IsSuccessStatusCode, "Transport failed " + result.StatusCode);
        Require(!result.Headers.Contains("Mcp-Session-Id"), "MCP must remain stateless across HTTP requests");
        Require(result.Headers.CacheControl?.NoStore == true, "MCP responses must not be cached");
        string body = await result.Content.ReadAsStringAsync(ct);
        return Parse(result.Content.Headers.ContentType!.MediaType == "application/json" ? body
            : body.Split('\n').Single(line => line.StartsWith("data:", StringComparison.Ordinal))[5..].Trim());
    }

    private static async Task RejectAsync(HttpClient http, CancellationToken ct, string? key,
        string message, string path = "/mcp", Action<HttpRequestHeaders>? configure = null,
        HttpStatusCode expected = HttpStatusCode.Unauthorized)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(message, Encoding.UTF8, "application/json")
        };
        // Pass a client without a default Authorization header, so absence and duplicates are tested on the wire.
        Require(http.DefaultRequestHeaders.Authorization == null, "Unexpected test authorization");
        if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        configure?.Invoke(request.Headers);
        using var reply = await http.SendAsync(request, ct);
        Require(reply.StatusCode == expected, $"Expected MCP {expected}, received {reply.StatusCode}");
        var body = await reply.Content.ReadAsStringAsync(ct);
        Require(!body.Contains(Fixture.Key) && !body.Contains(Fixture.OtherKey) &&
            (key == null || !body.Contains(key)), "Credential in rejection body");
    }

    internal static async Task HttpAsync(CancellationToken ct)
    {
        using var cert = Certificate();
        using var stub = new Fixture();
        await using var api = Backend(stub, cert);
        await api.StartAsync(ct);
        using var http = Client(api, cert);
        using var invalid = Client(api, cert);
        invalid.DefaultRequestHeaders.Authorization = null;
        await RejectAsync(invalid, ct, null, Initialize());
        await RejectAsync(invalid, ct, Fixture.Key, Initialize(), configure: headers => headers.Add("Origin", "https://unexpected.invalid"),
            expected: HttpStatusCode.Forbidden);
        await RejectAsync(invalid, ct, Fixture.Key, Initialize(), configure: headers => headers.Host = "unexpected.invalid",
            expected: HttpStatusCode.Forbidden);
        await RejectAsync(invalid, ct, Fixture.Key, Initialize(), "/mcp?extra=1", expected: HttpStatusCode.Forbidden);
        await RejectAsync(invalid, ct, Fixture.Key, Initialize(), new Uri(LocalAddress(api, "http"), "/mcp").AbsoluteUri,
            expected: HttpStatusCode.Forbidden);
        await RejectAsync(invalid, ct, Fixture.Key, new string(' ', (1 << 20) + 1), expected: HttpStatusCode.RequestEntityTooLarge);
        Task<JsonObject> Send(string message) => SendAsync(http, message, ct);
        var handshake = Result(await Send(Initialize()));
        Require(handshake["protocolVersion"]!.GetValue<string>() == "2025-11-25" &&
            handshake["serverInfo"]!["name"]!.GetValue<string>() == "infinitegpu" &&
            handshake["serverInfo"]!["version"]!.GetValue<string>() == typeof(InfiniteGpuHost).Assembly.GetName().Version!.ToString(),
            "Server handshake or version mismatch");
        var list = await DiscoverAsync(Send, 28);
        await OperationsAsync(Send, list, stub);
        await TransferCasesAsync(Send, list, stub, http, ct);
        stub.Revoked = true;
        await RejectAsync(invalid, ct, Fixture.Key, Call("template_get", list["template_get"]));
        stub.Revoked = false;
        http.DefaultRequestHeaders.Remove("MCP-Protocol-Version");
        http.DefaultRequestHeaders.Add("MCP-Protocol-Version", "2026-07-28");
        await NewProtocolAsync(message =>
        {
            string method = JsonNode.Parse(message)!["method"]!.GetValue<string>();
            http.DefaultRequestHeaders.Remove("Mcp-Method");
            http.DefaultRequestHeaders.Add("Mcp-Method", method);
            if (method == "tools/call") http.DefaultRequestHeaders.Add("Mcp-Name", "infinitegpu_key");
            return Send(message);
        });
        await api.StopAsync(ct);
        Require(stub.Logs.Clean, "MCP secret or tool input logged");
        Console.WriteLine("PASS T1.6 integrated HTTPS 2025-11-25 + 2026-07-28, key scope, origin, all 28 operations and file channel.");
    }

    private static async Task TransferCasesAsync(Func<string, Task<JsonObject>> send, Dictionary<string, JsonObject> samples,
        Fixture stub, HttpClient http, CancellationToken ct)
    {
        stub.WrongOrigin = true;
        Require(Error(await send(Call("uploads", samples["uploads"]))) == 502, "Untrusted storage");
        stub.WrongOrigin = false; stub.Expired = true;
        Require(Error(await send(Call("template_input", samples["template_input"]))) == 410, "Expired ticket");
        stub.Expired = false;
        string path = "/mcp/transfers/" + Data(await send(Call("template_input", samples["template_input"])))["transferId"]!.GetValue<string>();
        Require((int)(await http.PutAsync(path, new ByteArrayContent(new byte[10]), ct)).StatusCode == 413, "File size limit");
        byte[] source = [1, 2, 3, 4, 5];
        Require((await http.PutAsync(path, new ByteArrayContent(source), ct)).IsSuccessStatusCode, "File upload");
        Require((await http.PutAsync(path, new ByteArrayContent(source), ct)).StatusCode == HttpStatusCode.Gone, "Replayed upload");
        path = "/mcp/transfers/" + ResultHandle(Data(await send(Call("run_get", samples["run_get"]))));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Fixture.OtherKey);
        Require((await http.GetAsync(path, ct)).StatusCode == HttpStatusCode.Gone, "Cross-key access on the same account");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Fixture.Key);
        stub.Limited = true;
        Require((await http.GetAsync(path, ct)).StatusCode == HttpStatusCode.Gone, "Key changed after file issuance");
        stub.Limited = false;
        http.DefaultRequestHeaders.Range = new RangeHeaderValue(2, null);
        Require((await http.GetByteArrayAsync(path, ct)).SequenceEqual(source[2..]), "Range transfer");
        http.DefaultRequestHeaders.Range = null;
        stub.Revoked = true;
        Require((await http.GetAsync(path, ct)).StatusCode == HttpStatusCode.Unauthorized, "Revocation before transfer");
        stub.Revoked = false;
    }
}
