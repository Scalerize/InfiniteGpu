using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Language.Transformer;

internal static partial class SentencePieceChecks
{
    private static async Task HubAsync(DirectoryInfo root, CancellationToken ct)
    {
        var model = root.CreateSubdirectory("repository");
        var output = root.CreateSubdirectory("materialized");
        HybridTextChecks.WriteFixture(model.FullName, true, false);
        File.Delete(Path.Combine(model.FullName, "tokenizer.json"));
        File.WriteAllBytes(Path.Combine(model.FullName, "spiece.model"), new SentencePieceFixture(false).Proto());
        File.WriteAllText(Path.Combine(model.FullName, "tokenizer_config.json"), """{"add_eos_token":true,"add_bos_token":false}""");
        File.WriteAllText(Path.Combine(model.FullName, "added_tokens.json"), """{"<tag>":9}""");
        File.WriteAllText(Path.Combine(model.FullName, "special_tokens_map.json"), """{"additional_special_tokens":["<tag>"]}""");

        using var hub = new HubClient(new RepositoryFixture(model.FullName));
        var policy = new HubReadPolicy();
        var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct, policy);
        var catalog = bundle.ForCatalog();
        var decoder = JsonSerializer.Deserialize<HubRevision>(JsonSerializer.SerializeToUtf8Bytes(catalog.Decoder))!;
        var source = decoder.SentencePiece ?? throw new InvalidDataException("Missing pinned source.");
        var file = catalog.Files.Single(f => f.Name == "tokenizer.json");
        var expected = SentencePieceVocabulary.FromDirectory(model.FullName)!;
        Require(source == catalog.SentencePiece && source.Model == "spiece.model" && file.Content == null &&
            catalog.VocabularyBytes == expected.Length && decoder.VocabularyBytes == expected.Length &&
            file.Bytes == expected.Length && catalog.Files.All(f => f.Name != source.Model), "Wrong converted size or pinned source.");
        Require((await hub.TokenizerAsync(decoder, ct)).SequenceEqual(expected), "Wrong decoder file after catalog round trip.");
        await hub.DownloadAsync(catalog, file, Path.Combine(output.FullName, file.Name), ct);
        Require(File.ReadAllBytes(Path.Combine(output.FullName, file.Name)).SequenceEqual(expected), "Wrong staged vocabulary.");
        using var processor = new DecoderTokenizer(output.FullName);
        Require(processor.Encode("<tag>").SequenceEqual([9, 2]) && processor.Encode("abc").SequenceEqual([3, 4, 8, 2]),
            "Lost sidecar token assignments or BOS/EOS settings.");
        await Reject(() => hub.TokenizerAsync(decoder with { SentencePiece = source with { Model = "../x" } }, ct));
        await Reject(() => hub.TokenizerAsync(decoder with { SentencePiece = source with { Folder = (SentencePieceFolder)255 } }, ct));
        await Reject(() => hub.TokenizerAsync(decoder with { SentencePiece = source with { Digest = new string('0', 64) } }, ct));
        await Reject(() => hub.TokenizerAsync(decoder with { CompatibleTokenizer = true }, ct));
        await Reject(() => hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct,
            policy with { MaxMetadataBytes = expected.Length - 1 }));
        foreach (var (name, location) in new[]
        {
            ("tokenizer", SentencePieceFolder.Tokenizer), ("tokenizer-compat", SentencePieceFolder.Compatibility)
        })
        {
            var nested = root.CreateSubdirectory(name + "-repository");
            HybridTextChecks.WriteFixture(nested.FullName, true, false);
            File.Delete(Path.Combine(nested.FullName, "tokenizer.json"));
            string directory = nested.CreateSubdirectory(name).FullName;
            foreach (string metadata in new[] { "spiece.model", "tokenizer_config.json", "special_tokens_map.json", "added_tokens.json" })
                File.Copy(Path.Combine(model.FullName, metadata), Path.Combine(directory, metadata));
            File.WriteAllText(Path.Combine(nested.FullName, "tokenizer_config.json"), """{"add_eos_token":false}""");
            using var nestedHub = new HubClient(new RepositoryFixture(nested.FullName));
            var inspected = await nestedHub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, ct, policy);
            var revision = JsonSerializer.Deserialize<HubRevision>(JsonSerializer.SerializeToUtf8Bytes(inspected.ForCatalog().Decoder))!;
            Require(revision.SentencePiece?.Folder == location && (await nestedHub.TokenizerAsync(revision, ct)).SequenceEqual(expected),
                "A nested tokenizer was mixed with root metadata.");
        }
        Console.WriteLine($"PASS pinned native vocabulary {source.ModelBytes}B -> {file.Bytes}B, catalog regeneration, source and digest checks.");
    }
}
