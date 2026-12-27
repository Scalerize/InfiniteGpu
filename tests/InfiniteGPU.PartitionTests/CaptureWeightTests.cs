using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class CaptureWeightTests
{
    private static readonly byte[] Graph = "verified separately by the ONNX envelope"u8.ToArray();
    private static readonly string Digest = Convert.ToHexStringLower(SHA256.HashData(Graph));

    private static CaptureManifest Manifest(WeightConversion[] mappings)
    {
        static ModuleTensor State(string name) =>
            new(name, "float32", [new(2), new(3)], true, [name + "_alias"]);
        return new CaptureManifest(1, "onnx", "inference", new("transformers", Digest, new string('a', 40)),
            [new("x", "input", "float32", [new(1), new(3)])], [new("y", "output", "float32", [new(1), new(2)])],
            [], new("model.onnx", Graph.Length, Digest, 18, 10))
        {
            Capture = new("meta", null) { WeightConversions = mappings },
            Parameters = [State("q"), State("k"), State("v")],
            ExternalWeights = [new("packed", "weight.safetensors", 256, 72, "float32", [6, 3])]
        };
    }

    private static readonly WeightConversion Unpack = new(["packed"], ["q", "k", "v"], ["Chunk"]);

    [Fact]
    public void TheSourceAndDestinationHaveTheSameStorageTypeAndElementCount()
    {
        var manifest = Manifest([Unpack]);
        var read = Verify(manifest);
        Assert.Equal("packed", Assert.Single(read.ExternalWeights!).Name);
        Assert.Equal(["q", "k", "v"], Assert.Single(read.Capture!.WeightConversions!).Targets);
        Assert.Throws<InvalidDataException>(() => Verify(manifest with { Source = manifest.Source with { Kind = "module" } }));
        var weight = manifest.ExternalWeights![0];
        foreach (var other in new[] { weight with { Dtype = "int32" }, weight with { Shape = [6, 4] },
                     weight with { Shape = [long.MaxValue, 2] }, weight with { Shape = [-1] } })
            Assert.Throws<InvalidDataException>(() => Verify(manifest with { ExternalWeights = [other] }));
        Assert.Throws<InvalidDataException>(() => Verify(manifest with { ExternalWeights = [weight, weight] }));
    }

    [Fact]
    public void MissingNamesAliasesAndAmbiguousOrUntrustedTransformationsAreRejected()
    {
        foreach (var item in new[]
        {
            Unpack with { Targets = ["q", "v"] },
            Unpack with { Targets = ["q", "k", "q_alias"] },
            Unpack with { Targets = ["q", "k", "unknown"] },
            Unpack with { Sources = ["packed", "packed"] },
            Unpack with { Operations = ["Evaluate"] },
            Unpack with { Operations = [] }
        }) Assert.Throws<InvalidDataException>(() => Verify(Manifest([item])));
        Assert.Throws<InvalidDataException>(() => Verify(Manifest([Unpack, Unpack])));
    }

    private static CaptureManifest Verify(CaptureManifest manifest) =>
        CaptureManifest.Verify(JsonSerializer.SerializeToUtf8Bytes(manifest, JsonSerializerOptions.Web), Graph);
}
