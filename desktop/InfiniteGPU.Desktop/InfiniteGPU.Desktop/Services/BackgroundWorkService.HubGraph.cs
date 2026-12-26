using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services;

internal sealed record GraphImport(Guid TaskId, string Repository, string? Revision, string? File,
    int MaxModelMiB, bool Personal, int MaxExternalModelGiB = 0);
internal sealed record ImportedGraph(string Model, string Revision, string File, OnnxSignature Signature);

public sealed partial class BackgroundWorkService
{
    internal Task<ImportedGraph> ImportGraphAsync(GraphImport request, CancellationToken ct) =>
        ImportGraphAsync(request, _httpClient, _artifacts, _onnxParsingService, _settings.MaxArtifactMiB,
            () => Volatile.Read(ref _authToken), ct);

    internal static async Task<ImportedGraph> ImportGraphAsync(GraphImport request, HttpClient http,
        ArtifactClient artifacts, OnnxParsingService parser, int maxArtifactMiB, Func<string?> currentToken, CancellationToken ct)
    {
        if (request.TaskId == Guid.Empty || request.MaxModelMiB <= 0 || string.IsNullOrWhiteSpace(request.Repository))
            throw new ArgumentException("Missing model details.");
        string auth = currentToken() ?? throw new InvalidOperationException("Sign in first.");
        using var hub = new HubClient();
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Graph-");
        try
        {
            // Neither the Hub path nor a string supplied by the page becomes a local file name.
            var path = Path.Combine(temp.FullName, "model.onnx");
            long maxBytes = (long)Math.Min(maxArtifactMiB, request.MaxModelMiB) << 20;
            var graph = await hub.DownloadGraphAsync(request.Repository, request.Revision, request.File,
                path, maxBytes, ct).ConfigureAwait(false);
            OnnxPackageDto? pinned;
            await using (var source = File.OpenRead(path))
                pinned = await PinnedOnnxPackage.InspectAsync(hub, graph, source, maxBytes,
                    (long)Math.Clamp(request.MaxExternalModelGiB, 0, 512) << 30, ct).ConfigureAwait(false);
            var package = pinned != null ? new PreparedGraph(path, graph.Bytes) :
                await OnnxPackage.PrepareAsync(hub, graph, path, temp.FullName, maxBytes, ct).ConfigureAwait(false);
            var signature = await Task.Run(() => parser.GetInputOutputNames(package.Path, ct, selfContained: pinned == null), ct)
                .ConfigureAwait(false);
            if (signature.Inputs.Count == 0 || signature.Outputs.Count == 0)
                throw new InvalidDataException("A graph with tensor inputs and outputs is required.");

            var id = Guid.NewGuid();
            if (auth != currentToken()) throw new OperationCanceledException();
            var upload = await RequestUploadUrlAsync(http, request.TaskId, id, "model", "onnx",
                TaskUploadFileType.Model, auth, ct, request.Personal).ConfigureAwait(false);
            if (!ArtifactReference.IsFor(upload.BlobUri, request.TaskId, id, TaskUploadFileType.Model, "model", "onnx") ||
                !Uri.TryCreate(upload.UploadUri, UriKind.Absolute, out var address) || address.UserInfo.Length != 0 ||
                address.Fragment.Length != 0 || !artifacts.IsStorage(address))
                throw new InvalidDataException("Invalid graph upload destination.");

            await using var stream = new FileStream(package.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != package.Bytes) throw new InvalidDataException("Incomplete model download.");
            using var content = new StreamContent(stream);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.Add("x-ms-blob-type", "BlockBlob");
            if (pinned != null) content.Headers.Add("x-ms-meta-" + OnnxPackageDto.MetadataKey,
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(pinned, JsonSerializerOptions.Web)));
            using var response = await http.PutAsync(address, content, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (auth != currentToken()) throw new OperationCanceledException();
            return new(upload.BlobUri, graph.Revision, graph.File, signature);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
