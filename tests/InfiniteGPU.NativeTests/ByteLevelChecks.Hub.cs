using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Storage;

internal static partial class ByteLevelChecks
{
    // Attach real tokenizer data to a renamed, lightweight decoder. Only the checkpoint
    // header is read. None of the test weights or the source repository's code is run.
    private static async Task VerifySelectionAsync(string folder, byte[] expected)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Vocabulary-");
        try
        {
            string model = temp.CreateSubdirectory("renamed").FullName;
            string subfolder = Directory.CreateDirectory(Path.Combine(model, "tokenizer-compat")).FullName;
            string json = Path.Combine(subfolder, "tokenizer.json");
            var description = new DecoderConfig
            {
                ModelType = "gpt2", NumHiddenLayers = 1, HiddenSize = 4,
                VocabSize = 248320, NumAttentionHeads = 1, IntermediateSize = 16,
                MaxPositionEmbeddings = 512, TieWordEmbeddings = true, AttentionBias = true, MlpBias = true,
                Absolute = new("stack.", "gelu_new")
            };
            await File.WriteAllTextAsync(Path.Combine(model, "config.json"), """{"n_head":1}""");
            var slices = WeightLayout.ForStage(description.Shape, new(0, 1), false)
                .Select(t => new WeightSlice(t.Name, "model.safetensors", 0, t.Elements * 2, "F16", t.Dimensions)).ToArray();
            using (var file = File.Create(Path.Combine(model, "model.safetensors")))
            {
                file.Write(HubClient.CompactHeader(slices));
                file.SetLength(file.Position + slices.Sum(s => s.Length));
            }

            await File.WriteAllBytesAsync(json, expected);
            File.Copy(Path.Combine(folder, "tokenizer-compat", "tokenizer_config.json"), Path.Combine(subfolder, "tokenizer_config.json"));
            File.Copy(Path.Combine(folder, "tokenizer_config.json"), Path.Combine(model, "tokenizer_config.json"));
            File.Copy(Path.Combine(folder, "tiktoken.model"), Path.Combine(model, "tiktoken.model"));
            foreach (string name in new[] { "config.json", "model.safetensors", "merges.txt", "vocab.json" })
                await File.WriteAllTextAsync(Path.Combine(subfolder, name), "not selected");

            using (var hub = new HubClient(new RepositoryFixture(model)))
            {
                var policy = new HubReadPolicy(MaxMetadataBytes: expected.Length + 16384);
                var bundle = await hub.InspectAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default, policy);
                var selected = bundle.Files.Single(f => f.Name == "tokenizer.json");
                var config = bundle.Files.Single(f => f.Name == "tokenizer_config.json");
                if (bundle.Decoder is not { CompatibleTokenizer: true } revision ||
                    bundle.VocabularyBytes != expected.Length || revision.VocabularyBytes != expected.Length ||
                    selected.Remote != "tokenizer-compat/tokenizer.json" || config.Remote != "tokenizer-compat/tokenizer_config.json" ||
                    bundle.Files.Any(f => f.Name is "merges.txt" or "vocab.json" or "tiktoken.model"))
                    throw new InvalidDataException("Vocabulary selection or size mismatch.");
                var copy = JsonSerializer.Deserialize<HubRevision>(JsonSerializer.Serialize(revision))!;
                using var cache = new TensorCache(temp.CreateSubdirectory("cache").FullName, 2 * expected.Length);
                var path = await cache.FetchTokenizerAsync(hub, copy, default);
                var staged = Path.Combine(temp.FullName, "staged.json");
                await hub.DownloadAsync(bundle.ForCatalog(), selected, staged, default);
                foreach (string file in new[] { staged, Path.Combine(path, "tokenizer.json") })
                    if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(expected))
                        throw new InvalidDataException("Staged vocabulary differs from published bytes.");
            }

            File.Move(json, Path.Combine(model, "tokenizer.json"));
            await File.WriteAllTextAsync(json, "should not override a root tokenizer");
            using var primary = new HubClient(new RepositoryFixture(model));
            var root = await primary.ResolveAsync(RepositoryFixture.Repository, RepositoryFixture.Revision, default);
            if (root.CompatibleTokenizer || root.VocabularyBytes != expected.Length ||
                !LocalVocabulary.Build(model).AsSpan().SequenceEqual(expected))
                throw new InvalidDataException("A compatibility directory replaced the root tokenizer.");
            Console.WriteLine("PASS renamed repository, selection, leader cache, pipeline staging and root precedence.");
        }
        finally { temp.Delete(true); }
    }
}
