using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed partial class BridgeParityTests
{
    [Fact]
    public void TextLimitAppliesToBothFieldsInUtf8()
    {
        new LibraryText(new string('a', 65534), "\u00e9", 4096).Validate();
        foreach (var invalid in new LibraryText[]
        {
            new(new string('a', 65535), "\u00e9"), new("x", " "), new("foo\0bar"),
            new("", "x"), new("ok", MaxLength: 0), new("ok", MaxLength: 4097),
            new("ok", Generation: new(0)), new("ok", Generation: new(129)), new("ok", "pair", Generation: new(5))
        })
            Assert.Throws<InvalidDataException>(invalid.Validate);
    }

    private static async Task<byte[]> ProcessorAsync(string root, DirectoryInfo temp, byte[] graph,
        byte[] proof, CaptureManifest manifest, NamedOnnxValue[] inputs)
    {
        using var fixture = await ProcessorFixture.OpenAsync(root, temp, manifest, default);
        const int limit = ProcessorFixture.Limit;
        const string model = ProcessorFixture.Model;
        var (hub, selected, spec, kind, revision, generate) = fixture;
        var snapshot = await fixture.SnapshotAsync(default);
        var plain = await hub.SnapshotAsync(model, revision, limit, default);
        Assert.Null(plain.Processor);
        if (generate && File.Exists(Path.Combine(selected.FullName, "generation_config.json")))
            Assert.NotEqual(plain.Fingerprint(), snapshot.Fingerprint());
        else
            Assert.Equal(plain.Fingerprint(), snapshot.Fingerprint());
        var vocabulary = Assert.IsType<ProcessorSnapshot>(snapshot.Processor);
        vocabulary.WriteFiles(temp.FullName, default);
        var files = Directory.GetFiles(Path.Combine(temp.FullName, "processor"));
        Assert.Equal(Directory.GetFiles(Path.Combine(root, "processor")).Length, files.Length);
        foreach (var file in files)
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(root, "processor", Path.GetFileName(file))),
                await File.ReadAllBytesAsync(file));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            hub.SnapshotAsync(model, revision, limit, default,
                new HubReadPolicy(MaxMetadataBytes: (int)vocabulary.Bytes), processorKind: kind, includeGeneration: generate));
        int configuration = snapshot.MetadataFiles?.Values.Sum(bytes => bytes.Length) ?? snapshot.Configuration.Length;
        int total = checked(configuration + (int)vocabulary.Bytes +
            snapshot.Shards.Sum(shard => sizeof(long) + shard.Header.Length));
        var exact = await hub.SnapshotAsync(model, revision, limit, default,
            new HubReadPolicy(MaxMetadataBytes: total), processorKind: kind, includeGeneration: generate);
        Assert.Equal(vocabulary.Bytes, exact.Processor!.Bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            hub.SnapshotAsync(model, revision, limit, default,
                new HubReadPolicy(MaxMetadataBytes: total - 1), processorKind: kind, includeGeneration: generate));
        Assert.NotEqual(CaptureCache.Key(snapshot, "account", "worker", []),
            CaptureCache.Key(plain, "account", "worker", []));

        using var reply = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Combine(root, "reply.json")));
        var result = reply.RootElement.GetProperty("processor");
        TokenDecoder? decoder = null;
        if (kind == InputProcessor.Text)
            decoder = CheckText(snapshot, plain, manifest, graph, proof, inputs, result, root);
        else
            decoder = VerifyMedia(snapshot, plain, manifest, inputs, result, root, temp.FullName, spec);

        var (header, pinned) = ProcessorFixture.Bind(snapshot, graph, proof, default);
        if (generate)
        {
            var verified = await fixture.VerifyGenerationRequestAsync(snapshot, manifest, inputs, root, default);
            Assert.Equal(verified, decoder);
            await CheckGenerationAsync(hub, pinned, verified, proof, graph, temp, root);
        }
        return await fixture.MaterializeAsync(temp, header, pinned, default);
    }

    private static TokenDecoder? CheckText(CheckpointSnapshot snapshot, CheckpointSnapshot plain, CaptureManifest manifest,
        byte[] graph, byte[] proof, NamedOnnxValue[] inputs, JsonElement result, string root)
    {
        using var settings = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "request.json")));
        var spec = settings.RootElement.GetProperty("source").GetProperty("processor")
            .Deserialize<LibraryText>(JsonSerializerOptions.Web)!;
        var (tokens, report) = spec.Inputs(snapshot, manifest, result);
        if (spec.Generation == null)
        {
            Assert.True(report.Truncated);
            Assert.Equal(spec.MaxLength, report.Length);
            Assert.Null(report.Decoder);
        }
        else
        {
            Assert.False(report.Truncated);
            Assert.Equal(spec.Generation.MaxNewTokens, report.Decoder!.MaxNewTokens);
            Assert.Throws<InvalidDataException>(() => (spec with { Generation = null }).Inputs(snapshot, manifest, result));
        }
        Assert.Equal(report.ClassName, manifest.Capture!.Processor!.ClassName);
        Assert.Equal(tokens.Count, inputs.Length);
        foreach (var tensor in inputs)
            Assert.Equal(tensor.AsTensor<long>().ToArray(), tokens[tensor.Name]);
        Assert.DoesNotContain(spec.Text, Encoding.UTF8.GetString(proof));
        Assert.DoesNotContain(spec.Text, Encoding.UTF8.GetString(graph));
        Assert.Throws<InvalidDataException>(() => spec.Inputs(plain, manifest, result));
        Assert.Throws<InvalidDataException>(() => spec.Inputs(snapshot, manifest, null));
        Assert.Throws<InvalidDataException>(() => (spec with { MaxLength = report.Length - 1 }).Inputs(snapshot, manifest, result));
        Assert.Throws<InvalidDataException>(() => spec.Inputs(snapshot,
            manifest with { Capture = manifest.Capture with { Processor = null } }, result));
        void Refuse(Action<JsonNode> mutation)
        {
            var node = JsonNode.Parse(result.GetRawText())!;
            mutation(node);
            Assert.Throws<InvalidDataException>(() => spec.Inputs(snapshot, manifest, JsonSerializer.SerializeToElement(node)));
        }
        Refuse(node => node["sha256"] = new string('b', 64));
        Refuse(node => node["className"] = "AnotherProcessor");
        Refuse(node => node["tokens"]!["attention_mask"]![0] = 2);
        Refuse(node => node["tokens"]!["input_ids"]![1] = -1);
        Refuse(node => node["tokens"]!.AsObject().Remove("attention_mask"));
        Refuse(node => node["tokens"]!["extra"] = new JsonArray());
        if (report.Decoder != null)
            Refuse(node => node["tokens"]!["input_ids"]![1] = report.Decoder.VocabSize);
        return report.Decoder;
    }

    private static TokenDecoder? VerifyMedia(CheckpointSnapshot snapshot, CheckpointSnapshot plain, CaptureManifest manifest,
        NamedOnnxValue[] inputs, JsonElement result, string root, string folder, JsonElement spec)
    {
        bool audio = File.Exists(Path.Combine(root, "audio.wav"));
        string name = audio ? "audio.wav" : "image.bin";
        var data = File.ReadAllBytes(Path.Combine(root, name));
        var input = new LibraryMedia(audio ? "audio" : "image", data);
        var text = spec.TryGetProperty("text", out _) ? spec.Deserialize<LibraryText>(JsonSerializerOptions.Web) : null;
        var generation = spec.TryGetProperty("generation", out var settings) ?
            settings.Deserialize<TextGeneration>(JsonSerializerOptions.Web) : null;
        var options = JsonSerializer.SerializeToNode(input.Describe(text, generation), JsonSerializerOptions.Web);
        Assert.True(JsonNode.DeepEquals(options, JsonNode.Parse(spec.GetRawText())));
        if (text != null)
        {
            Assert.Throws<InvalidDataException>(() => input.Describe(text with { TextPair = "other" }));
            Assert.Throws<InvalidDataException>(() => input.Describe(text with { Generation = new(3) }));
        }
        input.Write(folder, default);
        Assert.Equal(data, File.ReadAllBytes(Path.Combine(folder, name)));
        Assert.NotEqual(CaptureCache.Key(snapshot, "account", "worker", [], data),
            CaptureCache.Key(snapshot, "account", "worker", [], data.AsSpan(1)));

        var arrays = Enumerable.Range(0, inputs.Length).Select(i =>
            File.ReadAllBytes(Path.Combine(root, "out", $"processor{i:000}.bin"))).ToArray();
        input.VerifyEncoder(manifest);
        var prepared = LibraryMedia.Inputs(snapshot, manifest, result, arrays, default, text?.MaxLength, generation);
        if (generation != null)
        {
            var decoder = Assert.IsType<TokenDecoder>(prepared.Decoder);
            Assert.Equal(manifest.Capture!.Generation!.TokenizerClass, decoder.ClassName);
            Assert.NotEqual(snapshot.Processor!.Sha256, decoder.Sha256);
            Assert.Equal(snapshot.Processor.VocabularySha256(), decoder.Sha256);
            Assert.Throws<InvalidDataException>(() => new LibraryMedia(audio ? "image" : "audio", data).VerifyEncoder(manifest));
            Assert.Throws<InvalidDataException>(() => input.Describe(new LibraryText("text"), generation));
            Assert.Throws<InvalidDataException>(() => input.Describe(null, new(129)));
            Assert.Throws<InvalidDataException>(() => LibraryMedia.Inputs(snapshot, manifest, result, arrays, default));
            Assert.Throws<InvalidDataException>(() => LibraryMedia.Inputs(snapshot, manifest, result, arrays, default,
                generation: new(generation.MaxNewTokens + 1)));
        }
        else Assert.Null(prepared.Decoder);
        Assert.Equal(manifest.Capture!.Processor!.ClassName, prepared.ClassName);
        if (text != null)
        {
            int length = result.GetProperty("tensors").GetProperty("input_ids").GetProperty("shape")[1].GetInt32();
            Assert.Equal(length, prepared.TextLength);
            Assert.Throws<InvalidDataException>(() => LibraryMedia.Inputs(snapshot, manifest, result, arrays, default));
            Assert.Throws<InvalidDataException>(() => LibraryMedia.Inputs(snapshot, manifest, result, arrays, default, length - 1));
        }
        else Assert.Null(prepared.TextLength);
        foreach (var tensor in inputs)
        {
            var output = prepared.Tensors[tensor.Name];
            Assert.Equal(File.ReadAllBytes(Path.Combine(root, tensor.Name + ".npy")), output);
        }

        Assert.Throws<InvalidDataException>(() => LibraryMedia.Inputs(plain, manifest, result, arrays, default, text?.MaxLength, generation));
        Assert.Throws<InvalidDataException>(() => LibraryMedia.Inputs(snapshot, manifest, null, arrays, default, text?.MaxLength, generation));
        Assert.Throws<InvalidDataException>(() => LibraryMedia.Inputs(snapshot, manifest, result, [], default, text?.MaxLength, generation));
        Assert.Throws<OperationCanceledException>(() => LibraryMedia.Inputs(snapshot, manifest, result, arrays, new(true), text?.MaxLength, generation));
        void Refuse(Action<JsonNode> mutation)
        {
            var node = JsonNode.Parse(result.GetRawText())!;
            mutation(node["tensors"]![inputs[0].Name]!);
            Assert.Throws<InvalidDataException>(() => LibraryMedia.Inputs(snapshot, manifest,
                JsonSerializer.SerializeToElement(node), arrays, default, text?.MaxLength, generation));
        }
        Refuse(node => node["file"] = "../processor000.bin");
        Refuse(node => node["bytes"] = 2);
        Refuse(node => node["shape"]![0] = 2);
        Refuse(node => node["dtype"] = "object");
        Refuse(node => node["sha256"] = new string('b', 64));
        arrays[0][0] ^= 1;
        Assert.Throws<InvalidDataException>(() => LibraryMedia.Inputs(snapshot, manifest, result, arrays, default, text?.MaxLength, generation));
        return prepared.Decoder;
    }
}
