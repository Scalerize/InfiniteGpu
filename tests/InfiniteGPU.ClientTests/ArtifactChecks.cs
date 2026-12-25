using System.Net;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Updates;

internal static partial class ArtifactChecks
{
    private static readonly ArtifactAddress Key = new(Guid.NewGuid(), Guid.NewGuid(), TaskUploadFileType.Output, "out/a-b", "npy");
    private const string Storage = "objects.invalid";
    private const string Secret = "synthetic-credential";
    private static string Digest(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));
    private static string Target(ArtifactAddress key)
    {
        var scope = key.FileType is TaskUploadFileType.Model or TaskUploadFileType.Input ? "source" : Digest("lease");
        return $"https://{Storage}/tasks-testing/v2/{Digest("owner")}/{key.TaskId:N}/{key.SubtaskId:N}/" +
            $"{scope}/{(int)key.FileType}/{Digest(key.InputName)}.{key.FileExtension}" +
            $"?sv=2026-01-01&spr=https&se=2030-01-01T00%3A00%3A00Z&sr=b&sp=r&rscc=private%2C%20no-store" +
            $"&rscd=attachment%3B%20filename%3D%22tensor-name.npy%22&rsct=application%2Foctet-stream&sig={Secret}%2B%2F%3D";
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static async Task RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await BridgeAsync(timeout.Token);
        await DestinationsAsync(timeout.Token);
        await FilesAsync(timeout.Token);
        await MediaAsync(timeout.Token);
    }

    private sealed class Api : HttpMessageHandler
    {
        internal Uri Location { get; set; } = new(Target(Key));
        internal HttpStatusCode Code { get; set; } = HttpStatusCode.Redirect;
        internal ArtifactAddress Expected { get; set; } = Key;
        internal int Calls { get; private set; }
        internal bool BadRequest { get; private set; }
        internal bool SimulateRedirect { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Calls++;
            if (request.Method != HttpMethod.Get || request.RequestUri?.AbsoluteUri != "https://api.invalid" + Expected ||
                request.Headers.Authorization?.Scheme != "Bearer" || request.Headers.Authorization.Parameter != Secret)
                BadRequest = true;
            if (SimulateRedirect) request.RequestUri = new Uri("https://elsewhere.invalid/api/tasks/artifact");
            return Task.FromResult(new HttpResponseMessage(Code) { RequestMessage = request, Headers = { Location = Location } });
        }
    }

    private static HttpClient LocalApi(Api api) => new(api) { BaseAddress = new Uri("https://api.invalid/") };

    private static async Task DestinationsAsync(CancellationToken ct)
    {
        var download = ArtifactDownload.Parse(Key.ToString())!;
        Check(download.SuggestedName == "tensor-out_a-b.npy", "Unsafe suggested file name.");
        foreach (var address in new[] { null, "", "https://elsewhere.invalid/" + Key, "file:///C:/data.npy",
            Key + "&x=test", Key + "#url", "//objects.invalid/task.npy", "/api/tasks/artifact?path=x" })
            Check(ArtifactDownload.Parse(address) == null, "Accepted an arbitrary artifact reference.");
        foreach (var extension in new[] { "flac", "avi", "ply", "gguf", "hdf5", "fits", "parquet", "newformat" })
        {
            var data = ArtifactDownload.Parse((Key with { FileExtension = extension }).ToString())!;
            Check(data.Extension == "." + extension && data.Accepts(@"C:\data\result." + extension), "Data extension was lost.");
        }
        foreach (var extension in new[] { "exe", "lnk", "MSI", "js", "html", "dll", "cmd", "ps1", "reg", "vbs" })
        {
            var protectedFile = ArtifactDownload.Parse((Key with { FileExtension = extension }).ToString())!;
            Check(protectedFile.Extension == ".bin" && protectedFile.SuggestedName.EndsWith(".bin") &&
                !protectedFile.Accepts(@"C:\data\payload." + extension), "Allowed executable extension.");
        }

        Check(download.Accepts(@"C:\User Data\Résultats\Tenseur 1.NPY"), "Rejected valid local data.");
        foreach (var path in new[] { "", @"file.npy", @"C:file.npy", @"\\host\share\x.npy", @"\\?\C:\file.npy",
            "//host/share/x.npy", @"C:\file.npy:stream.npy", @"C:\file.npy.exe", @"C:\file.npy ",
            @"C:\AUX.npy", @"C:\AUX .test.npy", @"C:\LPT¹.npy", @"C:\COM7.npy", @"C:\NUL.npy", @"C:\.npy",
            @"C:\folder\..\file.npy", @"C:\.\file.npy", @"C:\folder.\file.npy", @"C:\nul\file.npy", @"C:\bad*\file.npy",
            @"C:\folder\file?.npy", "C:\\folder\\x\u2066y.npy", "C:\\x\u202eabc.npy", "C:\\x\0y.npy" })
            Check(!download.Accepts(path), "Accepted an ambiguous or reserved file path.");

        var api = new Api();
        using var client = LocalApi(api);
        foreach (var type in Enum.GetValues<TaskUploadFileType>())
        {
            var key = Key with { InputName = type == TaskUploadFileType.Model ? "model" : "layer:a/...α#", FileType = type };
            api.Code = type == TaskUploadFileType.Model ? HttpStatusCode.TemporaryRedirect : HttpStatusCode.Redirect;
            api.Expected = key;
            api.Location = new Uri(Target(key));
            var artifact = ArtifactDownload.Parse(key.ToString())!;
            var resolved = await artifact.ResolveAsync(client, Secret, Storage, ct);
            Check(resolved == api.Location && !api.BadRequest, "Valid task artifact refused or wrong API request.");
        }
        api.Expected = Key;
        var valid = Target(Key);
        foreach (var address in new[] { "/relative", valid.Replace("https://", "http://"),
            valid.Replace(Storage, Storage + ".elsewhere.invalid"), valid.Replace(Storage, Storage + ":444"),
            valid.Replace(Storage, "name@" + Storage), valid.Replace(Storage, "@" + Storage), valid + "#other",
            valid.Replace(Key.TaskId.ToString("N"), Guid.NewGuid().ToString("N")),
            valid.Replace(Key.SubtaskId.ToString("N"), Guid.NewGuid().ToString("N")),
            valid.Replace(Digest(Key.InputName), Digest("wrong")), valid.Replace("/2/", "/3/"),
            valid.Replace(Digest("lease"), "source"), valid.Replace(".npy?", ".exe?"),
            valid.Replace("tasks-testing/v2", "tasks-testing/temp/../v2"), valid.Replace("sp=r", "sp=rw"),
            valid.Replace("spr=https", "spr=https,http"), valid.Replace("sr=b", "sr=c"), valid + "&sp=r",
            valid.Replace("sp=r", "SP=rw"), valid.Replace("sp=r", "s%70=rw"), valid.Replace("sig=", "ignored="),
            valid.Split('?')[0], valid + new string('s', 8193), $"https://{Storage}/unrelated.npy" })
        {
            api.Location = new Uri(address, UriKind.RelativeOrAbsolute);
            await RejectAsync(Secret);
        }
        api.Location = new Uri(valid);
        api.Code = HttpStatusCode.OK;
        await RejectAsync(Secret);
        api.Code = HttpStatusCode.Redirect;
        api.SimulateRedirect = true;
        await RejectAsync(Secret);
        var count = api.Calls;
        await RejectAsync("");
        await RejectAsync("bad\r\nvalue");
        Check(count == api.Calls && !api.BadRequest, "Missing credentials reached the transport.");
        foreach (var address in new[] { "http://api.invalid/", "https://user@api.invalid/", "https://api.invalid:8443/" })
        {
            var invalid = new Api();
            using var forbidden = new HttpClient(invalid) { BaseAddress = new Uri(address) };
            try { await download.ResolveAsync(forbidden, Secret, Storage, ct); }
            catch (UnauthorizedAccessException) { }
            Check(invalid.Calls == 0, "Bearer credentials reached an invalid API base.");
        }
        Console.WriteLine("PASS canonical references, safe Windows names, typed v2 storage paths and read-only redirects.");

        async Task RejectAsync(string credential)
        {
            try { await download.ResolveAsync(client, credential, Storage, ct); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException)
            {
                Check(!ex.Message.Contains(Secret, StringComparison.Ordinal), "Artifact error disclosed a credential.");
                return;
            }
            throw new InvalidOperationException("Accepted an invalid storage address or API response.");
        }
    }
}
