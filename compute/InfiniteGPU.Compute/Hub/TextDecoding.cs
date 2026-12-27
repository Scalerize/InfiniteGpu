using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Public vocabulary and model settings only. The prompt, parameters,
/// generated graph and Python sources are not part of this operation.</summary>
public sealed class TextDecoding
{
    private readonly TokenDecoder _decoder;
    private readonly ProcessorSnapshot _processor;
    private readonly byte[] _configuration;

    internal TextDecoding(TokenDecoder decoder, ProcessorSnapshot processor, byte[] configuration)
    {
        if (!decoder.IsValid() || processor.Kind != InputProcessor.Text || processor.Sha256 != decoder.Sha256 ||
            Convert.ToHexStringLower(SHA256.HashData(configuration)) != decoder.ConfigSha256)
            throw new InvalidDataException("This tokenizer does not match the captured version.");
        _decoder = decoder;
        _processor = processor;
        _configuration = configuration;
    }

    public void Write(string directory, int[] ids, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (ids is not { Length: > 0 } || ids.Length > _decoder.MaxNewTokens ||
            ids.Any(id => (uint)id >= (uint)_decoder.VocabSize))
            throw new InvalidDataException("Expected token IDs in the decoder's vocabulary.");
        var request = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            decode = new { _decoder.ClassName, _decoder.Sha256, _decoder.ConfigSha256, tokenIds = ids }
        }, JsonSerializerOptions.Web);
        _processor.WriteFiles(directory, ct);
        var source = Directory.CreateDirectory(Path.Combine(directory, "snapshot"));
        Create(Path.Combine(source.FullName, "config.json"), _configuration);
        Create(Path.Combine(directory, "request.json"), request);

        static void Create(string file, byte[] contents)
        {
            using var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write);
            stream.Write(contents);
        }
    }
}

public sealed partial class HubClient
{
    public async Task<TextDecoding> GetTextDecoderAsync(PinnedTokenDecoder decoder, CancellationToken ct)
    {
        if (decoder is not { Decoder: { } reference, File.Length: > 0 and <= 1024 } || !reference.IsValid() ||
            !HubRevision.ValidName(decoder.Repository) || !HubRevision.ValidCommit(decoder.Revision) ||
            !HubGraph.IsCapture(decoder.File, decoder.Digest))
            throw new InvalidDataException("Expected a text processor at a pinned public revision.");
        int end = decoder.File.LastIndexOf('/');
        string folder = decoder.File[..(end + 1)];
        var location = HubLocation.Parse(decoder.Repository) with { Folder = folder };
        var policy = new HubReadPolicy();
        var manifest = await ReadRepositoryAsync(location.Repository, decoder.Revision, policy, ct);
        if (folder.Length > 0) manifest = Subdirectory(manifest, folder);
        var config = manifest.Files.SingleOrDefault(f => f.Remote == "config.json");
        if (config == null || config.Bytes is <= 0 or > 4194304 || config.Bytes > policy.MaxMetadataBytes)
            throw new InvalidDataException("Missing or oversized decoder configuration.");
        var data = await ReadDescriptionAsync(location.Resolve(manifest.Revision, config.Remote), config, policy, ct);
        if (Convert.ToHexStringLower(SHA256.HashData(data)) != reference.ConfigSha256)
            throw new InvalidDataException("The selected vocabulary has a different configuration.");
        var processor = await ReadProcessorAsync(location, manifest, policy, data.Length, InputProcessor.Text, ct);
        return new(reference, processor, data);
    }
}
