using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.TestHost;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Region = InfiniteGPU.Runtime.TensorRegion;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class SamplingTests
{
    private const int Rows = 8;
    private const int Cols = 128;
    private const int Budget = 1 << 20;
    private static readonly TensorSpec Matrix = new(ScalarType.Float32, [Rows, Cols]);

    private static NodeProto Source(string name)
    {
        var node = new NodeProto { OpType = name, Output = { "t1" } };
        if (name is "RandomNormal" or "RandomUniform")
            node.Attribute.Add(new AttributeProto { Name = "shape", Type = Attr.Ints, Ints = { Rows, Cols } });
        else node.Input.Add("t0");
        node.Attribute.Add(Float("seed", 47));
        if (name is "RandomNormal" or "RandomNormalLike")
        {
            node.Attribute.Add(Float("mean", 3));
            node.Attribute.Add(Float("scale", 2));
        }
        else if (name is "RandomUniform" or "RandomUniformLike")
        {
            node.Attribute.Add(Float("low", -2));
            node.Attribute.Add(Float("high", 4));
        }
        else if (name == "Multinomial")
        {
            node.Attribute.Add(new AttributeProto { Name = "sample_size", Type = Attr.Int, I = 17 });
            node.Attribute.Add(new AttributeProto { Name = "dtype", Type = Attr.Int, I = (int)ScalarType.Int64 });
        }
        return node;
    }

    private static AttributeProto Float(string name, float value) => new() { Name = name, Type = Attr.Float, F = value };
    private static int Version(LibrarySchema schema) => Math.Max(OnnxOperations.MinimumOpset, schema.Since!.Value);
    private static RandomSample Bind(NodeProto node, int opset) =>
        Assert.IsType<RandomSample>(OnnxOperations.Normalize(node, opset, 2));

    internal static void CheckBinding(LibrarySchema schema)
    {
        var node = Source(schema.Name);
        var call = Bind(node, Version(schema));
        Assert.Equal(OperationKind.RandomSample, call.Kind);
        node.Attribute.Add(Float("unrecognized", 0));
        Assert.Null(OnnxOperations.Normalize(node, Version(schema), 2));
    }

    internal static int VerifyRevision(LibrarySchema schema, SignatureEvidence proof, SessionOptions options)
    {
        int version = Version(schema);
        var node = Source(schema.Name);
        var op = Bind(node, version);
        var region = new Region([Matrix], [new(op, [0])], [1], Budget);
        var raw = RegionModel.Build(region, default);
        raw.OpsetImport[0].Version = version;
        raw.Graph.Node.Clear();
        if (op.Distribution == SampleDistribution.Bernoulli)
        {
            // Use an independent uniform vector to check every trial, including p = 0 and p = 1.
            node = new NodeProto { OpType = "RandomUniformLike", Input = { "t0" }, Output = { "t1" },
                Attribute = { Float("seed", 47) } };
        }
        raw.Graph.Node.Add(node);
        var values = new float[Rows * Cols];
        for (int i = 0; i < values.Length; ++i)
            values[i] = op.Distribution == SampleDistribution.Bernoulli ? (i % 5) / 4f : (i % 7) * 0.125f;
        byte[][] data = [MemoryMarshal.AsBytes(values.AsSpan()).ToArray()];
        byte[] reference = OnnxRevisionTests.RunFloatRevision(raw, region, data, options);
        if (op.Distribution == SampleDistribution.Bernoulli)
        {
            var random = MemoryMarshal.Cast<byte, float>(reference);
            for (int i = 0; i < random.Length; ++i) random[i] = random[i] < values[i] ? 1f : 0f;
        }
        var result = proof.For(schema).Execute(region, data, default, default);
        var actual = Assert.Single(result.Tensors);
        Assert.Equal(reference, actual);
        if (op.Distribution == SampleDistribution.Categorical)
        {
            var indices = MemoryMarshal.Cast<byte, long>(actual).ToArray();
            Assert.Equal(Rows * 17, indices.Length);
            Assert.All(indices, index => Assert.InRange(index, 0, Cols - 1));
            Assert.True(indices.Distinct().Count() > 5);
            return indices.Length;
        }
        var samples = MemoryMarshal.Cast<byte, float>(actual).ToArray();
        Assert.Equal(values.Length, samples.Length);
        switch (op.Distribution)
        {
            case SampleDistribution.Normal:
                Assert.InRange(samples.Average(), 2.5f, 3.5f);
                Assert.InRange(samples.Average(x => (x - 3) * (x - 3)), 2.5f, 5.5f);
                break;
            case SampleDistribution.Uniform:
                Assert.All(samples, x => Assert.InRange(x, -2f, MathF.BitDecrement(4f)));
                Assert.InRange(samples.Average(), 0.5f, 1.5f);
                break;
            case SampleDistribution.Bernoulli:
                for (int i = 0; i < samples.Length; ++i)
                {
                    Assert.True(samples[i] is 0 or 1);
                    if (values[i] is 0 or 1) Assert.Equal(values[i], samples[i]);
                }
                Assert.InRange(samples.Average(), 0.4f, 0.6f);
                break;
        }
        return samples.Length;
    }

    [Theory]
    [InlineData("RandomUniform")]
    [InlineData("RandomNormal")]
    [InlineData("RandomUniformLike")]
    [InlineData("RandomNormalLike")]
    [InlineData("Multinomial")]
    [InlineData("Bernoulli")]
    public void GeneratorStateBelongsToOneExecutable(string name)
    {
        var node = Source(name);
        var op = Bind(node, 22);
        var region = new Region([Matrix], [new(op, [0])], [1], Budget);
        float[] probabilities = Enumerable.Repeat(0.5f, Rows * Cols).ToArray();
        byte[][] data = [MemoryMarshal.AsBytes(probabilities.AsSpan()).ToArray()];
        using var cache = new OrtRegionSession(OrtRegionBackend.Cpu(1), 2, Budget);
        Assert.False(cache.CanRetain(region, default));
        byte[] first;
        using (var executable = cache.Compile(region, default))
        {
            first = Assert.Single(executable.Run(data, default));
            byte[] second = Assert.Single(executable.Run(data, default));
            Assert.False(first.AsSpan().SequenceEqual(second));
        }
        using var fresh = cache.Compile(region, default);
        Assert.Equal(first, Assert.Single(fresh.Run(data, default)));
        Assert.Equal(0, cache.CachedPrograms);
        node.Attribute.Remove(node.Attribute.Single(x => x.Name == "seed"));
        var unseeded = Bind(node, 22);
        Assert.Null(unseeded.Seed);
        var dynamicRegion = new Region([Matrix], [new(unseeded, [0])], [1], Budget);
        Assert.DoesNotContain(RegionModel.Build(dynamicRegion, default).Graph.Node.SelectMany(x => x.Attribute),
            a => a.Name == "seed");
    }

    [Fact]
    public void IncorrectParametersAndOversizedDrawsFailBeforeAllocation()
    {
        var normal = Source("RandomNormal");
        normal.Attribute.Single(x => x.Name == "scale").F = -1;
        Assert.Null(OnnxOperations.Normalize(normal, 22, 2));
        var uniform = Source("RandomUniform");
        uniform.Attribute.Add(Float("seed", 5));
        Assert.Null(OnnxOperations.Normalize(uniform, 22, 2));
        var like = Source("RandomUniformLike");
        like.Attribute.Add(Float("mean", 2));
        Assert.Null(OnnxOperations.Normalize(like, 22, 2));
        var indices = Source("Multinomial");
        indices.Attribute.Single(x => x.Name == "sample_size").I = 0;
        Assert.Null(OnnxOperations.Normalize(indices, 22, 2));
        Assert.Throws<InvalidDataException>(() => new RandomSample(SampleDistribution.Normal, ScalarType.Float32,
            dimensions: [int.MaxValue, int.MaxValue]));
    }
}
