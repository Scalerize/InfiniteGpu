using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class EnvelopeTests
{
    private static ExecutionAdmission Inspect(ModelProto model, long memory = 1024 * 1024, int tensors = 65536) =>
        new(model.ToByteArray(), memory, tensors, default);

    [Theory]
    [InlineData("initializer")]
    [InlineData("sparse-index")]
    [InlineData("attribute")]
    [InlineData("attribute-list")]
    [InlineData("sparse-list")]
    [InlineData("branch")]
    [InlineData("graph-list")]
    [InlineData("location-only")]
    public void RejectsExternalStorageInEveryContainerWithoutReadingFiles(string kind)
    {
        var model = Chain(1);
        var external = new TensorProto
        {
            Name = "unavailable", DataType = 1, Dims = { 1 },
            ExternalData = { new StringStringEntryProto { Key = "location", Value = "fixture.bin" } }
        };
        var attr = new AttributeProto { Name = "option" };
        var body = new GraphProto { Name = "branch", Initializer = { external } };
        switch (kind)
        {
            case "initializer": model.Graph.Initializer.Add(external); break;
            case "sparse-index": model.Graph.SparseInitializer.Add(new SparseTensorProto { Indices = external }); break;
            case "attribute": attr.T = external; break;
            case "attribute-list": attr.Tensors.Add(external); break;
            case "sparse-list": attr.SparseTensors.Add(new SparseTensorProto { Values = external }); break;
            case "branch": attr.G = body; break;
            case "graph-list": attr.Graphs.Add(body); break;
            case "location-only":
                external.ExternalData.Clear();
                external.DataLocation = TensorProto.Types.DataLocation.External;
                attr.T = external;
                break;
        }
        model.Graph.Node[0].Attribute.Add(attr);
        Assert.Throws<NotSupportedException>(() => Inspect(model));
        Assert.Throws<NotSupportedException>(() => Parser.Deserialize(model.ToByteArray()));
    }

    [Fact]
    public void RejectsAmbiguousGraphsAndMalformedWeightsBeforeNativeSessionCreation()
    {
        var bytes = Chain(1).ToByteArray();
        byte[] duplicate = [.. bytes, .. bytes];
        Assert.Throws<InvalidDataException>(() => ModelInputs.Read(duplicate, default));
        Assert.Throws<InvalidDataException>(() => Parser.Deserialize(duplicate));
        Assert.Throws<InvalidDataException>(() => Parser.Deserialize(bytes[..^1]));
        var model = AdmissionTests.Weighted();
        model.Graph.Initializer[0].RawData = ByteString.CopyFrom(new byte[8]);
        Assert.Throws<InvalidDataException>(() => Inspect(model));
        model = Chain(1);
        model.Graph.Initializer.Add(new TensorProto { Name = "empty", DataType = 1, Dims = { 0, int.MaxValue, int.MaxValue, 8 } });
        Assert.Throws<OverflowException>(() => Inspect(model));
    }

    [Fact]
    public void LimitsRankGraphNestingAndMetadataBeforeMaterializingThem()
    {
        var model = Chain(1);
        for (int i = 0; i < 256; i++) model.Graph.Input[0].Type.TensorType.Shape.Dim.Add(new TensorShapeProto.Types.Dimension());
        Assert.Throws<NotSupportedException>(() => ModelInputs.Read(model.ToByteArray(), default));
        Assert.Throws<NotSupportedException>(() => Inspect(model));
        model = Chain(1);
        var branch = model.Graph.Node[0];
        for (int level = 0; level < 9; level++)
        {
            var next = Op("Identity", ["x"], "y");
            branch.Attribute.Add(new AttributeProto { Name = "branch", G = new GraphProto { Node = { next } } });
            branch = next;
        }
        Assert.Throws<NotSupportedException>(() => Inspect(model));
        model = Chain(1);
        model.DocString = new string('a', (1 << 20) + 1);
        Assert.Throws<NotSupportedException>(() => Inspect(model, 4 << 20));
    }

    [Theory]
    [InlineData("example.invalid", "Identity")]
    [InlineData("com.microsoft", "UserDefinedFunction")]
    [InlineData("", "Loop")]
    [InlineData("", "Scan")]
    public void UnsupportedOperationsAreRejectedWithoutExecutingThem(string domain, string op)
    {
        var graph = Chain(1);
        graph.Graph.Node[0].Domain = domain;
        graph.Graph.Node[0].OpType = op;
        Assert.Throws<NotSupportedException>(() => Inspect(graph));
    }

    [Fact]
    public void ModelCannotOverrideHostConfigurationOrExceedIndividualEndpointLimits()
    {
        var graph = Chain(1);
        graph.MetadataProps.Add(new StringStringEntryProto { Key = "ort_config", Value = "{}" });
        Assert.Throws<NotSupportedException>(() => Parser.Deserialize(graph.ToByteArray()));
        graph.MetadataProps.Clear();
        graph.Graph.Node[0].Input.Add(Enumerable.Repeat("x", OnnxEnvelope.MaxEndpoints));
        Assert.Throws<NotSupportedException>(() => Parser.Deserialize(graph.ToByteArray()));
        graph = Chain(1);
        graph.Graph.Initializer.Add(new TensorProto { Name = "rank", Dims = { Enumerable.Repeat(1L, 257) } });
        Assert.Throws<NotSupportedException>(() => Parser.Deserialize(graph.ToByteArray()));
    }

    [Fact]
    public void DynamicControlValuesMustBeRecheckedOnCacheHit()
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("shape", 7, 2));
        graph.Node.Add(Op("ConstantOfShape", ["shape"], "out"));
        graph.Output.Add(Tensor("out", 1, "x", "y"));
        var budget = Inspect(model);
        var safe = Input("shape", new long[] { 2, 4 }, 2);
        Assert.InRange(budget.Verify([safe], default), 1, 1024 * 1024);
        Assert.Throws<InsufficientMemoryException>(() =>
            budget.Verify([Input("shape", new long[] { 1024, 1024 }, 2)], default));
        Assert.InRange(budget.Verify([safe], default), 1, 1024 * 1024);
    }

    [Fact]
    public void UnknownInputAndFalseOutputDeclarationsCannotOverrideTheActualDimensions()
    {
        var model = Model();
        model.Graph.Input.Add(Tensor("n", 7, 1));
        model.Graph.Initializer.Add(new TensorProto { Name = "base", DataType = 1, Dims = { 1 }, FloatData = { 2f } });
        model.Graph.Node.Add(Op("Tile", ["base", "n"], "y"));
        model.Graph.Output.Add(Tensor("y", 1, 3));
        var admission = Inspect(model);
        Assert.Throws<InvalidDataException>(() => admission.Verify([], default));
        Assert.Throws<ArgumentException>(() => admission.Verify([Input("n", new long[] { 4096 }, 1)], default));
        Assert.True(admission.Verify([Input("n", new long[] { 3 }, 1)], default) > 0);
    }

    [Fact]
    public void RawWeightInspectionBorrowsTheBufferWhilePublicDeserializationRemainsIndependent()
    {
        var model = Chain(1);
        model.Graph.Initializer.Add(new TensorProto { Name = "table", DataType = 2,
            Dims = { 4 << 20 }, RawData = ByteString.CopyFrom(new byte[4 << 20]) });
        var bytes = model.ToByteArray();
        var own = Parser.Deserialize(bytes);
        long start = GC.GetAllocatedBytesForCurrentThread();
        var borrowed = Parser.ReadForCompilation(bytes, false, default);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - start, 1, 512 * 1024);
        Array.Fill(bytes, (byte)1);
        Assert.Equal(0, own.Graph.Initializer[0].RawData.Span[0]);
        Assert.Equal(1, borrowed.Graph.Initializer[0].RawData.Span[0]);
    }
}
