using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using InfiniteGPU.Backend.Shared.Options;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Backend.Features.Inference.Application;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Artifacts.Infrastructure;

public sealed partial class TaskArtifactStorage : IDisposable
{
    private readonly BlobContainerClient _container;
    private readonly SemaphoreSlim _setup = new(1, 1);
    private volatile bool _ready;
    private readonly bool _emulator;
    private readonly TimeSpan _uploadTtl;
    private readonly TimeSpan _readTtl;

    public TaskArtifactStorage(BlobServiceClient blobs, IOptions<AzureStorageOptions> options, IWebHostEnvironment host)
    {
        _emulator = blobs.Uri.IsLoopback && (host.IsDevelopment() || host.IsEnvironment("Testing"));
        if (!_emulator && blobs.Uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Storage must use HTTPS.");
        _container = blobs.GetBlobContainerClient($"{options.Value.InferenceContainerName}-{host.EnvironmentName.ToLowerInvariant()}");
        _uploadTtl = TimeSpan.FromMinutes(options.Value.UploadUrlTtlMinutes);
        _readTtl = TimeSpan.FromMinutes(options.Value.ReadUrlTtlMinutes);
    }

    private async Task EnsureContainerAsync(CancellationToken ct)
    {
        if (_ready) return;
        await _setup.WaitAsync(ct);
        try
        {
            if (_ready) return;
            await _container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
            _ready = true;
        }
        finally { _setup.Release(); }
    }

    internal static bool IsSource(TaskUploadFileType type) => type is TaskUploadFileType.Model or TaskUploadFileType.Input;

    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string OwnerPrefix(string owner)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        return $"v2/{Hash(owner)}/";
    }

    private BlobClient Resolve(ArtifactAddress key, string owner, Guid? lease)
    {
        // The URL in SQL is stable. The object behind an output is immutable and private to its producing attempt.
        // Hash arbitrary ONNX names as-is: "layer/a", "layer:a" and "layer-a" must never share storage.
        string scope = IsSource(key.FileType) ? "source" : Hash((lease ?? throw new UnauthorizedAccessException()).ToString("N"));
        var path = $"{OwnerPrefix(owner)}{key.TaskId:N}/{key.SubtaskId:N}/{scope}/{(int)key.FileType}/{Hash(key.InputName)}.{key.FileExtension}";
        return _container.GetBlobClient(path);
    }

    internal async Task<long> SizeAsync(ArtifactAddress key, string owner, CancellationToken ct) =>
        (await DescribeAsync(key, owner, ct)).Bytes;

    internal readonly record struct Source(long Bytes, OnnxPackageDto? Package, string? ETag = null,
        DateTimeOffset? Expires = null);

    internal async Task<Source> DescribeAsync(ArtifactAddress key, string owner, CancellationToken ct)
    {
        if (!IsSource(key.FileType)) throw new ArgumentException("Expected an uploaded input artifact.");
        try
        {
            var response = await Resolve(key, owner, null).GetPropertiesAsync(cancellationToken: ct);
            if (response.Value.ContentLength is <= 0 or > int.MaxValue)
                throw new ArgumentException("An ONNX artifact is empty or too large. Use sharded weights for larger models.");
            long bytes = response.Value.ContentLength;
            if (!response.Value.Metadata.TryGetValue(OnnxPackageDto.MetadataKey, out var metadata))
            {
                return Versioned(response);
            }
            if (key.FileType != TaskUploadFileType.Model || key.InputName != "model" ||
                !key.FileExtension.Equals("onnx", StringComparison.OrdinalIgnoreCase) || metadata.Length > 4096)
                throw new ArgumentException("Expected ONNX source metadata.");
            var package = JsonSerializer.Deserialize<OnnxPackageDto>(Convert.FromBase64String(metadata), JsonSerializerOptions.Web);
            if (!PinnedProgram.Valid(package, bytes))
                throw new ArgumentException("Invalid pinned ONNX export.");
            return new(bytes, package);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new ArgumentException("Invalid ONNX source metadata.");
        }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404)
        {
            throw new ArgumentException("A required file has not been uploaded for this task.");
        }
    }

    private static Source Versioned(Azure.Response<BlobProperties> response)
    {
        // BlobProperties.ExpiresOn is non-nullable even without an expiry header.
        DateTimeOffset? expiry = response.GetRawResponse().Headers.Contains("x-ms-expiry-time")
            ? response.Value.ExpiresOn : null;
        return new(response.Value.ContentLength, null, response.Value.ETag.ToString(), expiry);
    }

    internal async Task<long> ConfirmAsync(ArtifactAddress key, string owner, Guid lease, long? expectedBytes, CancellationToken ct) =>
        (await ConfirmVersionAsync(key, owner, lease, expectedBytes, ct)).Bytes;

    internal async Task<Source> ConfirmVersionAsync(
        ArtifactAddress key, string owner, Guid lease, long? expectedBytes, CancellationToken ct)
    {
        var properties = await Resolve(key, owner, lease).GetPropertiesAsync(cancellationToken: ct);
        if (properties.Value.ContentLength <= 0 || expectedBytes.HasValue && properties.Value.ContentLength != expectedBytes.Value)
            throw new InvalidDataException("A provider artifact is missing or incomplete.");
        return Versioned(properties);
    }

    internal async Task<(Uri Uri, DateTimeOffset Expires)> UploadAsync(ArtifactAddress key, string owner, Guid? lease, CancellationToken ct)
    {
        await EnsureContainerAsync(ct);
        var expires = DateTimeOffset.UtcNow + _uploadTtl;
        return (Sign(Resolve(key, owner, lease), expires, BlobSasPermissions.Create), expires);
    }

    internal Uri Read(ArtifactAddress key, string owner, Guid? lease, DateTimeOffset? deadline = null)
    {
        var expires = DateTimeOffset.UtcNow + _readTtl;
        if (deadline is { } stop && stop < expires) expires = stop;
        if (expires <= DateTimeOffset.UtcNow) throw new UnauthorizedAccessException();
        return Sign(Resolve(key, owner, lease), expires, BlobSasPermissions.Read, key);
    }

    private Uri Sign(BlobClient blob, DateTimeOffset expires, BlobSasPermissions permissions, ArtifactAddress? file = null)
    {
        if (!blob.CanGenerateSasUri) throw new InvalidOperationException("Storage signing credentials are missing.");
        var sas = new BlobSasBuilder
        {
            BlobContainerName = _container.Name, BlobName = blob.Name, Resource = "b", ExpiresOn = expires,
            Protocol = _emulator ? SasProtocol.HttpsAndHttp : SasProtocol.Https
        };
        if (file is { } download)
        {
            string name = new(download.InputName.Take(72).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
            string extension = ArtifactReference.DownloadExtension(download.FileExtension);
            sas.ContentType = "application/octet-stream";
            sas.ContentDisposition = $"attachment; filename=\"tensor-{name}.{extension}\"";
            sas.CacheControl = "private, no-store";
        }
        sas.SetPermissions(permissions);
        return blob.GenerateSasUri(sas);
    }

    public void Dispose() => _setup.Dispose();
}
