using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class SparseTensorTests
{
    private static ModelProto Bias(bool coordinates, bool raw)
    {
        var model = Model();
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, 2, 3));
        graph.Output.Add(Tensor("y", 1, 2, 3));
        graph.Node.Add(Op("Add", ["x", "bias"], "y"));
        var indices = new TensorProto { DataType = 7, Dims = { 2 } };
        if (coordinates) indices.Dims.Add(2);
        long[] positions = coordinates ? [0, 1, 1, 2] : [1, 5];
        if (raw) indices.RawData = ByteString.CopyFrom(MemoryMarshal.AsBytes(positions.AsSpan()));
        else indices.Int64Data.Add(positions);
        graph.SparseInitializer.Add(new SparseTensorProto
        {
            Dims = { 2, 3 }, Indices = indices,
            Values = new TensorProto { Name = "bias", DataType = 1, Dims = { 2 }, FloatData = { 1, -3 } }
        });
        return model;
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void CompilesAndRunsEitherIndexLayout(bool coordinates, bool raw)
    {
        var source = Bias(coordinates, raw);
        var feed = Input("x", new float[] { 1, 2, 3, 4, 5, 6 }, 2, 3);
        var bytes = source.ToByteArray();
        var stage = Assert.Single(Compiler.Compile(bytes, [feed], 1 << 20, 1));
        var admission = new ExecutionAdmission(stage.ModelBytes, 1 << 20, 4096, default);
        admission.Verify([feed], default);
        var result = Inference.Run(admission.Executable, [feed]);
        Assert.Equal(new float[] { 1, 3, 3, 4, 5, 3 }, result["y"].AsTensor<float>().ToArray());
        var (_, total) = SparseTensorData.Measure(source.Graph.SparseInitializer[0]);
        Assert.Equal(coordinates ? 64L : 48L, total);
    }

    [Fact]
    public void OmittedIndicesAreAllowedForEmptyData()
    {
        var model = Bias(false, false);
        var sparse = model.Graph.SparseInitializer[0];
        sparse.Indices = null;
        sparse.Values.Dims[0] = 0;
        sparse.Values.FloatData.Clear();
        var admission = new ExecutionAdmission(model.ToByteArray(), 1 << 20, 4096, default);
        var published = ModelProto.Parser.ParseFrom(admission.Executable).Graph.SparseInitializer[0];
        Assert.Equal(0L, Assert.Single(published.Indices.Dims));
        var feed = Input("x", new float[] { 1, 2, 3, 4, 5, 6 }, 2, 3);
        admission.Verify([feed], default);
        var result = Inference.Run(admission.Executable, [feed]);
        Assert.Equal(feed.AsTensor<float>().ToArray(), result["y"].AsTensor<float>().ToArray());
    }

    [Theory]
    [InlineData("values")]
    [InlineData("indices")]
    [InlineData("dimension")]
    [InlineData("type")]
    [InlineData("size")]
    [InlineData("duplicate")]
    [InlineData("order")]
    [InlineData("column")]
    [InlineData("row")]
    [InlineData("linear")]
    public void RejectsAnInvalidSparseInitializerBeforeRewritingAnyNode(string fault)
    {
        var model = Bias(fault != "linear", false);
        var sparse = model.Graph.SparseInitializer[0];
        var positions = sparse.Indices.Int64Data;
        switch (fault)
        {
            case "values": sparse.Values = null; break;
            case "indices": sparse.Indices = null; break;
            case "dimension": sparse.Dims[0] = 0; break;
            case "type": sparse.Indices.DataType = 6; break;
            case "size": sparse.Indices.Dims[0] = 1; break;
            case "duplicate": positions[2] = 0; positions[3] = 1; break;
            case "order": positions[2] = positions[3] = 0; break;
            case "column": positions[1] = 3; break;
            case "row": positions[0] = -1; break;
            case "linear": positions[1] = 6; break;
        }
        byte[] bytes = model.ToByteArray();
        Assert.Throws<InvalidDataException>(() => Parser.Deserialize(bytes));
        Assert.Throws<InvalidDataException>(() => new ExecutionAdmission(bytes, 1 << 20, 4096, default));
    }
}
