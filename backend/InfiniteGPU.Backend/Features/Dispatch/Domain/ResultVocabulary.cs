using System.Text;
using System.Text.Json;

namespace InfiniteGPU.Backend.Features.Dispatch.Domain;

/// <summary>Bind the requester's pinned decoder at settlement, before the lease is released.
/// A worker can return token IDs but cannot select a tokenizer or a remote repository.</summary>
internal static class ResultVocabulary
{
    private sealed record Stage(string? RunMode, Partition? Partition, OnnxCompilationDto? Compilation);
    private sealed record Partition(bool IsTerminal);

    internal static string Bind(string report, string specification)
    {
        if (!specification.Contains(OnnxPackageDto.DecoderMarker, StringComparison.Ordinal)) return report;
        var stage = JsonSerializer.Deserialize<Stage>(specification, JsonSerializerOptions.Web);
        if (stage is not { RunMode: "inference", Partition.IsTerminal: true,
                Compilation.Package: { Captured: true, Digest: { } digest, TextDecoder: { } decoder } package }
            || !decoder.IsValid()) return report;

        var pinned = new PinnedTokenDecoder(package.Repository, package.Revision, package.File, digest, decoder);
        using var document = JsonDocument.Parse(report);
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            foreach (var field in document.RootElement.EnumerateObject())
                if (!field.NameEquals("textDecoder")) field.WriteTo(json);
            json.WritePropertyName("textDecoder");
            JsonSerializer.Serialize(json, pinned, JsonSerializerOptions.Web);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, checked((int)stream.Length));
    }
}
