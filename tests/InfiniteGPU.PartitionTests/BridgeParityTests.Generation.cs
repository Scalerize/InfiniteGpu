using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed partial class BridgeParityTests
{
    private static async Task CheckGenerationAsync(HubClient hub, HubGraph graph, TokenDecoder decoder,
        byte[] proof, byte[] model, DirectoryInfo temp, string root)
    {
        void Reject(Action<JsonNode> mutate)
        {
            var node = JsonNode.Parse(proof)!;
            mutate(node);
            Assert.Throws<InvalidDataException>(() =>
                CaptureManifest.Verify(JsonSerializer.SerializeToUtf8Bytes(node), model));
        }
        Reject(n => n["capture"]!["generation"]!["eosTokenIds"] = new JsonArray(0, 0));
        Reject(n => n["capture"]!["generation"]!["maxNewTokens"] = 129);
        Reject(n => n["capture"]!["generation"]!["forcedBosTokenId"] = decoder.VocabSize);
        Reject(n => n["outputs"]![1]!["shape"]![0] = 1);
        Reject(n => n["outputs"]![0]!["shape"]![1] = decoder.MaxNewTokens + 1);
        Reject(n => n["inputs"]![0]!["shape"]![0] = "sequence");
        Reject(n => n["capture"]!["generation"]!["tokenizerClass"] = "../invalid");
        Reject(n => n["capture"]!["generation"]!["encoderInput"] = "decoder_input_ids");
        Reject(n => n["source"]!["task"] = "invalid");
        Reject(n => n["capture"]!["processor"] = null);

        var pin = new PinnedTokenDecoder(graph.Repository, graph.Revision, graph.File, graph.Digest!, decoder);
        var other = new string('a', 64);
        foreach (var forged in new[]
        {
            pin with { File = "../" + pin.File }, pin with { Revision = "main" },
            pin with { Digest = other }, pin with { Repository = "https://example.invalid/path" },
            pin with { Decoder = decoder with { ClassName = "../not_local" } },
            pin with { Decoder = decoder with { ConfigSha256 = other } },
            pin with { Decoder = decoder with { Sha256 = other } }
        })
            await Assert.ThrowsAsync<InvalidDataException>(() => hub.GetTextDecoderAsync(forged, default));

        var text = await hub.GetTextDecoderAsync(pin, default);
        string directory = temp.CreateSubdirectory("decode").FullName;
        foreach (var invalid in new int[][] { [], [-1], [decoder.VocabSize], new int[decoder.MaxNewTokens + 1] })
            Assert.Throws<InvalidDataException>(() => text.Write(directory, invalid, default));
        Assert.Empty(Directory.GetFileSystemEntries(directory));

        using var oracle = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "expected.json")));
        int[] ids = FlattenIntegers(oracle.RootElement.GetProperty("generated_ids").GetProperty("values"))
            .Take(oracle.RootElement.GetProperty("generated_length").GetProperty("values")[0].GetInt32())
            .Select(id => checked((int)id)).ToArray();
        text.Write(directory, ids, default);
        var staged = TextDecoding.ReadVerified(directory);
        Assert.Equal(ids, staged.Ids);
        Assert.Equal(Path.Combine(directory, "processor"), staged.Directory);
        using var control = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(directory, "request.json")));
        Assert.Equal(ids, control.RootElement.GetProperty("decode").GetProperty("tokenIds").Deserialize<int[]>());
        Assert.Equal(["config.json"], Directory.GetFiles(Path.Combine(directory, "snapshot")).Select(Path.GetFileName));
        var vocabulary = Directory.GetFiles(Path.Combine(root, "processor")).Select(Path.GetFileName)
            .Where(name => name is not ("preprocessor_config.json" or "processor_config.json")).Order().ToArray();
        Assert.Equal(vocabulary, Directory.GetFiles(Path.Combine(directory, "processor")).Select(Path.GetFileName).Order());
        Assert.Equal(2 + vocabulary.Length, Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Length);
        Assert.Throws<IOException>(() => text.Write(directory, ids, default));
    }
}
