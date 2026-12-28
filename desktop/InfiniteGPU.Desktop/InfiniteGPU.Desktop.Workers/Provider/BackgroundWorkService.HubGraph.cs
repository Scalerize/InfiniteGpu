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
    int MaxModelMiB, bool Personal, int MaxExternalModelGiB = 0, bool Capture = false,
    string? BaseModel = null, double AdapterScale = 1, string? LibraryTask = null, string? ClassName = null,
    LowRankLayout? AdapterLayout = null, string? ProgramFile = null, string? Operation = null,
    LibraryGeneration? Generation = null, LibraryText? Processor = null, string? Call = null,
    TextGeneration? MediaGeneration = null)
{
    // Supplied only by the native picker after reviewing the exact local bytes.
    [System.Text.Json.Serialization.JsonIgnore]
    internal LocalModuleBundle? ApprovedProgram { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    internal LibraryMedia? SelectedMedia { get; init; }
}
internal sealed record ImportedGraph(string Model, string Revision, string File, OnnxSignature Signature,
    string Repository, System.Collections.Generic.IReadOnlyDictionary<string, long[]>? Tokens = null,
    ProcessedText? Processor = null, PreparedMedia? Media = null);

public sealed partial class BackgroundWorkService
{
    internal Task<ImportedGraph> ImportGraphAsync(GraphImport request, CancellationToken ct) =>
        ImportGraphAsync(request, _httpClient, _artifacts, _onnxParsingService, _settings.MaxArtifactMiB,
            () => Volatile.Read(ref _authToken), ct);

    internal static async Task<ImportedGraph> ImportGraphAsync(GraphImport request, HttpClient http,
        ArtifactClient artifacts, OnnxParsingService parser, int maxArtifactMiB, Func<string?> currentToken, CancellationToken ct)
    {
        if (request.TaskId == Guid.Empty || request.MaxModelMiB <= 0 || string.IsNullOrWhiteSpace(request.Repository) ||
            (request.ApprovedProgram == null) != (request.ProgramFile == null) ||
            request.SelectedMedia != null && (request.Processor?.TextPair != null || request.Processor?.Generation != null) ||
            request.MediaGeneration != null && (request.SelectedMedia == null || request.Processor != null ||
                !request.MediaGeneration.IsValid() || request.LibraryTask != null || request.ClassName != null) ||
            request.Call != null && (!request.Capture || request.Processor != null || request.SelectedMedia != null ||
                request.Generation != null || request.ProgramFile != null) ||
            (request.Processor != null || request.SelectedMedia != null) && (!request.Capture || request.Generation != null ||
                request.ProgramFile != null || request.Operation != null) ||
            request.Generation != null && (!request.Capture || request.Operation != null || request.ProgramFile != null ||
                request.BaseModel != null || request.LibraryTask != null || request.ClassName != null) ||
            request.Operation != null && (!request.Capture || request.Operation is not ("encode" or "decode") ||
                request.ProgramFile != null || request.BaseModel != null || request.LibraryTask != null || request.ClassName != null) ||
            request.ProgramFile != null && (!request.Capture || request.ClassName != null || request.LibraryTask != null ||
                request.BaseModel != null || request.AdapterLayout != null))
            throw new ArgumentException("Missing model details.");
        string auth = currentToken() ?? throw new InvalidOperationException("Sign in first.");
        using var hub = new HubClient();
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Graph-");
        try
        {
            // Neither the Hub path nor a string supplied by the page becomes a local file name.
            var path = Path.Combine(temp.FullName, "model.onnx");
            long maxBytes = (long)Math.Min(maxArtifactMiB, request.MaxModelMiB) << 20;
            long maxExternalBytes = (long)Math.Clamp(request.MaxExternalModelGiB, 0, 512) << 30;
            var capture = request.Capture
                ? await CaptureGraphAsync(hub, request, path, maxBytes, maxExternalBytes, auth, ct).ConfigureAwait(false)
                : null;
            var graph = capture?.Graph ?? await hub.DownloadGraphAsync(request.Repository, request.Revision, request.File,
                    path, maxBytes, ct).ConfigureAwait(false);
            OnnxPackageDto? pinned;
            await using (var source = File.OpenRead(path))
                pinned = await PinnedOnnxPackage.InspectAsync(hub, graph, source, maxBytes, maxExternalBytes, ct)
                    .ConfigureAwait(false);
            if ((capture?.Processor?.Decoder ?? capture?.Media?.Decoder) is { } decoder)
            {
                if (pinned?.Captured != true || !decoder.IsValid())
                    throw new InvalidDataException("Text decoding requires a pinned library graph.");
                pinned = pinned with { TextDecoder = decoder };
            }
            var package = pinned != null ? new PreparedGraph(path, graph.Bytes) :
                await OnnxPackage.PrepareAsync(hub, graph, path, temp.FullName, maxBytes, ct).ConfigureAwait(false);
            var signature = await Task.Run(() => parser.GetInputOutputNames(package.Path, ct, selfContained: pinned == null), ct)
                .ConfigureAwait(false);
            if (capture != null)
                signature = signature with { KernelProfile = KernelProfileDto.ForCapture(signature.KernelProfile) };
            if (signature.Inputs.Count == 0 || signature.Outputs.Count == 0)
                throw new InvalidDataException("A graph with tensor inputs and outputs is required.");

            await using var stream = new FileStream(package.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
                65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (stream.Length != package.Bytes) throw new InvalidDataException("Incomplete model download.");
            var uploader = new ModelUploader(http, artifacts, request.TaskId, Guid.NewGuid(), request.Personal,
                auth, currentToken);
            var reference = await uploader.UploadAsync(stream, "model", "onnx", ct, pinned).ConfigureAwait(false);
            return new(reference, graph.Revision, graph.File, signature, graph.Repository, capture?.Tokens,
                capture?.Processor, capture?.Media);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private sealed class ModelUploader(HttpClient http, ArtifactClient artifacts, Guid taskId, Guid id, bool personal,
        string auth, Func<string?> currentToken)
    {
        internal async Task<string> UploadAsync(Stream stream, string name, string extension, CancellationToken ct,
            OnnxPackageDto? pinned = null)
        {
            using var content = new StreamContent(stream);
            if (auth != currentToken()) throw new OperationCanceledException();
            var upload = await RequestUploadUrlAsync(http, taskId, id, name, extension,
                TaskUploadFileType.Model, auth, ct, personal).ConfigureAwait(false);
            if (!ArtifactReference.IsFor(upload.BlobUri, taskId, id, TaskUploadFileType.Model, name, extension) ||
                !Uri.TryCreate(upload.UploadUri, UriKind.Absolute, out var address) || address.UserInfo.Length != 0 ||
                address.Fragment.Length != 0 || !artifacts.IsStorage(address))
                throw new InvalidDataException("Invalid model upload destination.");
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            content.Headers.Add("x-ms-blob-type", "BlockBlob");
            if (pinned != null) content.Headers.Add("x-ms-meta-" + OnnxPackageDto.MetadataKey,
                Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(pinned, JsonSerializerOptions.Web)));
            if (auth != currentToken()) throw new OperationCanceledException();
            using var response = await http.PutAsync(address, content, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (auth != currentToken()) throw new OperationCanceledException();
            return upload.BlobUri;
        }
    }
}
