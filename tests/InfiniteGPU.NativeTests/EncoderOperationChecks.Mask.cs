using System.Text;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

internal static partial class EncoderOperationChecks
{
    private const string Marker = "<predict>";
    private static bool Custom(Head head) => head is Head.CustomMask or Head.CustomJsonMask;
    private static bool Masked(Head head) => head == Head.TiedMask || Custom(head);

    private static void ConfigureMask(string directory, Head head, string[] words)
    {
        if (Custom(head)) words[4] = Marker;
        string path = Path.Combine(directory, "vocab.txt");
        File.WriteAllLines(path, words);
        if (!Custom(head)) return;
        File.WriteAllText(Path.Combine(directory, "tokenizer_config.json"),
            """{"mask_token":{"content":"<predict>","special":true},"mask_token_id":4}""");
        File.WriteAllText(Path.Combine(directory, "special_tokens_map.json"), """{"mask_token":"<predict>"}""");
        if (head != Head.CustomJsonMask) return;
        File.WriteAllBytes(Path.Combine(directory, "tokenizer.json"),
            LocalVocabulary.Build(directory, null, words.Length, CancellationToken.None, Marker));
        // A primary tokenizer takes precedence over a stale split vocabulary.
        words[4] = "unused";
        File.WriteAllLines(path, words);
    }

    private static async Task MaskMetadataAsync(string source, CancellationToken ct)
    {
        new Fixture().Write(source, Head.CustomJsonMask);
        string settings = Path.Combine(source, "tokenizer_config.json");
        string map = Path.Combine(source, "special_tokens_map.json");
        string vocabulary = Path.Combine(source, "tokenizer.json");
        string original = await File.ReadAllTextAsync(map, ct);
        await File.WriteAllTextAsync(map, """{"mask_token":"[MASK]"}""", ct);
        await Omitted();
        await File.WriteAllTextAsync(map, original, ct);
        await File.WriteAllTextAsync(settings, """{"mask_token":"<predict>","mask_token_id":6}""", ct);
        await Omitted();
        await File.WriteAllTextAsync(settings, """{"mask_token":"<predict>","mask_token_id":4}""", ct);
        var tokens = await File.ReadAllTextAsync(vocabulary, ct);
        await File.WriteAllTextAsync(vocabulary, tokens.Replace("predict", "removed", StringComparison.Ordinal), ct);
        await Omitted();
        File.Delete(vocabulary);
        await Omitted();

        if (!Has("vocab.json", """{"<predict>":4}""") ||
            !Has("tokenizer.json", """{"model":{"vocab":[["x",0],["y",0],["z",0],["v",0],["<predict>",0]]}}""") ||
            !Has("tokenizer.json", """{"added_tokens":[{"content":"<predict>","id":4}]}""") ||
            Has("tokenizer.json", """{"added_tokens":[{"content":"<predict>","id":4}],"model":{"vocab":{"<predict>":3}}}""") ||
            Has("tokenizer.json", """{"model":{"vocab":{"other":4}},"padding":{"<predict>":4}}""") ||
            Has("vocab.json", """{"<predict>":90}"""))
            throw new InvalidDataException("A mask token was not uniquely associated with its vocabulary row.");
        Console.WriteLine("PASS absent, inconsistent and out-of-range mask markers preserve the unaffected operations.");

        bool Has(string name, string data) => new MaskVocabulary(new EncoderMask(Marker, 4), 11, ct)
            .Contains(name, Encoding.UTF8.GetBytes(data));

        async Task Omitted()
        {
            var snapshot = new RepositoryFixture.Snapshot(RepositoryFixture.Repository, RepositoryFixture.Revision, source)
                { Tag = "fill-mask" };
            using var hub = new HubClient(new RepositoryFixture(snapshot));
            var model = await hub.InspectAsync(snapshot.Repository, snapshot.Revision, ct);
            if (model.Supports("fill-mask") || !model.Supports("feature-extraction") ||
                !model.Supports("sentence-similarity") || !model.Supports(model.Tag))
                throw new InvalidDataException("Invalid mask settings changed a sibling capability.");
        }
    }

    private static async Task InvalidMaskDigestAsync(HubClient hub, PipelineBundle bundle, string path, CancellationToken ct)
    {
        var settings = bundle.Files.Single(f => f.Name == "tokenizer_config.json");
        if (settings.Content == null || settings.Digest is not { Length: 64 })
            throw new InvalidDataException("Mask settings lack an integrity check.");
        try
        {
            await hub.DownloadAsync(bundle, settings with { Digest = new string('0', 64) }, path, ct);
        }
        catch (InvalidDataException) when (!File.Exists(path)) { return; }
        throw new InvalidDataException("A modified mask description was staged.");
    }
}
