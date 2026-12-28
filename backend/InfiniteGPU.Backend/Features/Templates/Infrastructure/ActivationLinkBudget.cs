using System.Text.Json;
using InfiniteGPU.Backend.Features.Artifacts.Infrastructure;
using InfiniteGPU.Backend.Features.Templates.Application;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Backend.Features.Templates.Infrastructure;

/// <summary>Measure the configured storage endpoint without an upload or a live lease.</summary>
internal sealed class ActivationLinkBudget(TaskArtifactStorage storage) : IActivationLinkBudget
{
    private readonly Lazy<int> _bytes = new(() =>
    {
        // IDs and owner hashes have a fixed printed length. The only variable part of the escaped
        // query is the SAS signature. Use an inert address and retain only the measured length.
        var key = new ArtifactAddress(Guid.Empty, Guid.Empty, TaskUploadFileType.Output, "activation", "igpa");
        return MaximumBytes(storage.Read(key, nameof(ActivationLinkBudget), Guid.Empty));
    });

    public int MaximumJsonBytes => _bytes.Value;

    internal static int MaximumBytes(Uri address)
    {
        string url = address.AbsoluteUri;
        int length = JsonEncodedText.Encode(url).EncodedUtf8Bytes.Length;
        var signature = address.Query.TrimStart('?').Split('&').SingleOrDefault(p => p.StartsWith("sig=", StringComparison.Ordinal));
        if (signature == null) throw new InvalidDataException("Missing activation URL signature.");
        string encoded = signature[4..];
        int raw = Uri.UnescapeDataString(encoded).Length;
        return checked(length - JsonEncodedText.Encode(encoded).EncodedUtf8Bytes.Length + 3 * raw);
    }
}
