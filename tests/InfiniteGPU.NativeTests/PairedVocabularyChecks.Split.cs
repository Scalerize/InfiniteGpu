using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using static InfiniteGPU.Compute.Models.PairedSentencePiece;

internal static partial class PairedVocabularyChecks
{
    // Build an asymmetric pair from a tiny tied fixture. The input gains a language
    // tag, while two output words are renumbered only in the target dictionary.
    private static async Task SplitAsync(string[] args, CancellationToken ct)
    {
        if (args is not [var path, var source, var inputIds, var outputIds, var translated])
            throw new ArgumentException("Expected a complete paired vocabulary case.");
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-SplitPieces-");
        try
        {
            string Local(string part) => Path.Combine(temp.FullName, part);
            foreach (string part in new[] { Source, Target, Vocabulary, "config.json" })
                File.Copy(Path.Combine(path, part), Local(part));
            var original = new SafeTensorArchive(path);
            var shared = original.Resolve("model.shared.weight");
            int rows = checked((int)shared.Dimensions[0]);
            if (shared.DType != "F32") throw new InvalidDataException("This split fixture uses F32 input weights.");
            LocalCheckpoint.Write(temp.FullName, original.Tensors.ToArray());
            File.WriteAllText(Local("tokenizer_config.json"), """{"separate_vocabs":true}""");
            await MissingAsync(temp.FullName, TargetVocabulary, ct);

            var table = TokenMetadata.Vocabulary(File.ReadAllBytes(Local(Vocabulary)), rows, ct);
            const string tag = ">>fixture<<";
            table.Add(tag, rows);
            File.WriteAllBytes(Local(Vocabulary), JsonSerializer.SerializeToUtf8Bytes(table));
            var description = JsonNode.Parse(File.ReadAllBytes(Local("config.json")))!.AsObject();
            description["vocab_size"] = checked(rows + 1);
            description["decoder_vocab_size"] = rows;
            description["share_encoder_decoder_embeddings"] = false;
            File.WriteAllText(Local("config.json"), description.ToJsonString());
            WriteSplitWeights(temp.FullName, original, shared);
            File.WriteAllText(Local("tokenizer_config.json"), "{}");
            await MissingAsync(temp.FullName, TargetVocabulary, ct);

            table.Remove(tag);
            var target = Array.ConvertAll(outputIds.Split(','), int.Parse);
            string a = table.Single(p => p.Value == target[0]).Key;
            string b = table.Single(p => p.Value == target[1]).Key;
            (table[a], table[b]) = (table[b], table[a]);
            File.WriteAllBytes(Local(TargetVocabulary), JsonSerializer.SerializeToUtf8Bytes(table));
            for (int i = 0; i < target.Length; i++)
                target[i] = target[i] == table[a] ? table[b] : target[i] == table[b] ? table[a] : target[i];
            await VerifyAsync([temp.FullName, tag + source, $"{rows},{inputIds}", string.Join(',', target), translated], ct);
            Console.WriteLine($"PASS split source and target vocabularies, {rows + 1} vs {rows} rows, independent IDs.");
        }
        finally { temp.Delete(true); }
    }

    private static void WriteSplitWeights(string path, SafeTensorArchive original, WeightSlice shared)
    {
        string augmented = Path.Combine(path, "augmented.tmp");
        var encoder = shared with
        {
            Name = "model.encoder.embed_tokens.weight", File = augmented, Offset = 0,
            Dimensions = [shared.Dimensions[0] + 1, shared.Dimensions[1]],
            Length = checked(shared.Length + shared.Dimensions[1] * sizeof(float))
        };
        using (var input = File.OpenRead(shared.File))
        using (var output = File.Create(augmented))
        {
            input.Position = shared.Offset;
            byte[] data = new byte[checked((int)shared.Length)];
            input.ReadExactly(data);
            output.Write(data);
            output.SetLength(encoder.Length);
        }
        var decoder = shared with { Name = "model.decoder.embed_tokens.weight" };
        LocalCheckpoint.Write(path, [.. original.Tensors.Where(t => t.Name != shared.Name), decoder, encoder]);
        File.Delete(augmented);
    }

    private static async Task MissingAsync(string path, string missing, CancellationToken ct)
    {
        var snapshot = new RepositoryFixture.Snapshot(RepositoryFixture.Repository, RepositoryFixture.Revision,
            path, fileName => fileName != missing);
        using var incomplete = new HubClient(new RepositoryFixture(snapshot));
        try { _ = await incomplete.InspectAsync(snapshot.Repository, snapshot.Revision, ct); }
        catch (NotSupportedException error) when (error.Message.Contains(missing, StringComparison.Ordinal)) { return; }
        throw new InvalidDataException($"Checkpoint admitted without {missing}.");
    }
}
