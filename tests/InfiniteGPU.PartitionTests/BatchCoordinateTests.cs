using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class BatchCoordinateTests
{
    private static readonly float[] Samples = Enumerable.Range(1, 20).Select(i => (float)i).ToArray();
    private static NamedOnnxValue[] Inputs() => [Input("x", Samples, 5, 4)];

    private static ModelProto Coordinates()
    {
        var model = Model("independent_indexed_updates");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 4));
        graph.Output.Add(Tensor("y", 1, "batch", 4));
        graph.Initializer.Add(new TensorProto { Name = "zero", DataType = 7, Int64Data = { 0 } });
        graph.Initializer.Add(new TensorProto { Name = "one", DataType = 7, Int64Data = { 1 } });
        graph.Initializer.Add(new TensorProto { Name = "last", DataType = 7, Dims = { 1 }, Int64Data = { -1 } });
        graph.Initializer.Add(new TensorProto { Name = "cols", DataType = 7, Dims = { 4 }, Int64Data = { 0, 1, 2, 3 } });
        graph.Node.Add(Op("Shape", ["x"], "shape"));
        graph.Node.Add(Op("Gather", ["shape", "zero"], "batch-count"));
        graph.Node.Add(Op("Range", ["zero", "batch-count", "one"], "ordinal"));
        graph.ValueInfo.Add(Tensor("ordinal", 7, "batch"));
        graph.Node.Add(Op("Unsqueeze", ["ordinal", "last"], "rows"));
        graph.Node.Add(Op("Expand", ["rows", "shape"], "all-rows"));
        graph.Node.Add(Op("Expand", ["cols", "shape"], "all-columns"));
        graph.Node.Add(Op("Unsqueeze", ["all-rows", "last"], "first-coordinate"));
        graph.Node.Add(Op("Unsqueeze", ["all-columns", "last"], "second-coordinate"));
        var coordinates = Op("Concat", ["first-coordinate", "second-coordinate"], "coordinates");
        coordinates.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int, I = -1 });
        graph.Node.Add(coordinates);
        graph.Node.Add(Op("Neg", ["x"], "negative"));
        graph.Node.Add(Op("ScatterND", ["x", "coordinates", "negative"], "y"));
        return model;
    }

    [Fact]
    public void IdentityRowCoordinatesPreserveEachSampleWhenBatchesAreUneven()
    {
        var model = Coordinates().ToByteArray();
        var inputs = Inputs();
        var stages = Compiler.Compile(model, inputs, 64 << 10, 3, microBatchCount: 2);
        var combined = new List<float>();
        for (int batch = 0; batch < 2; ++batch)
        {
            var feeds = InferenceTensors.Slice(inputs, batch, 2).ToArray();
            combined.AddRange(Inference.Compare(model, stages, feeds)["y"].AsTensor<float>());
        }
        Assert.Equal(Samples.Select(i => -i), combined);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GatherElementsPreservesBothDataAndIndexAlignment(bool sharedTable)
    {
        var model = Model("per_row_gather");
        var graph = model.Graph;
        graph.Input.Add(Tensor("indices", 7, "batch", 2));
        long[] indices = [1, 0, 3, 1, 2, 1, 0, -1, 3, 3];
        var inputs = new List<NamedOnnxValue> { Input("indices", indices, 5, 2) };
        if (sharedTable)
            graph.Initializer.Add(new TensorProto { Name = "x", DataType = 1, Dims = { 4, 2 },
                FloatData = { 1, 2, 3, 4, 5, 6, 7, 8 } });
        else
        {
            graph.Input.Add(Tensor("x", 1, "batch", 4));
            inputs.AddRange(Inputs());
        }
        var gather = Op("GatherElements", ["x", "indices"], "gathered");
        gather.Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int,
            I = sharedTable ? 0 : -1 });
        graph.Node.Add(gather);
        graph.Initializer.Add(new TensorProto { Name = "one", DataType = 7, Int64Data = { 1 } });
        graph.Node.Add(Op("CastLike", ["one", "gathered"], "typed"));
        graph.Node.Add(Op("Add", ["gathered", "typed"], "y"));
        graph.Output.Add(Tensor("y", 1, "batch", 2));
        var source = model.ToByteArray();
        var stages = Compiler.Compile(source, inputs, 64 << 10, 2, microBatchCount: 3);
        var expected = Inference.Run(source, inputs)["y"].AsTensor<float>().ToArray();
        var actual = Enumerable.Range(0, 3).SelectMany(index =>
            Inference.Compare(source, stages, InferenceTensors.Slice(inputs, index, 3).ToArray())["y"].AsTensor<float>());
        Assert.Equal(expected, actual);

        if (sharedTable) return;
        gather.Attribute[0].I = 0; // May now read another row, including a row held by a different PC.
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), inputs, 64 << 10, 1, microBatchCount: 3));
    }

    private static ModelProto IndexedRead()
    {
        var model = Coordinates();
        var graph = model.Graph;
        graph.Node.RemoveAt(graph.Node.Count - 1);
        graph.Node.Add(Op("GatherND", ["negative", "coordinates"], "y"));
        // A sliced Shape and scalar Squeeze carry a dimension, not sample values.
        graph.Node.RemoveAt(1);
        graph.Node.RemoveAt(0);
        graph.Initializer.Add(new TensorProto { Name = "width", DataType = 7, Dims = { 1 }, Int64Data = { 4 } });
        var leading = Op("Shape", ["x"], "leading");
        leading.Attribute.Add(new AttributeProto { Name = "end", Type = AttributeProto.Types.AttributeType.Int, I = -1 });
        graph.Node.Insert(0, leading);
        graph.Node.Insert(1, Op("Squeeze", ["leading"], "batch-count"));
        graph.Node.Insert(2, Op("Reshape", ["batch-count", "last"], "first-dimension"));
        graph.Node.Insert(3, Op("Concat", ["first-dimension", "width"], "shape"));
        graph.Node[3].Attribute.Add(new AttributeProto { Name = "axis", Type = AttributeProto.Types.AttributeType.Int });
        return model;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public void ReadOnlyWithinTheCurrentRow(int batches)
    {
        var model = IndexedRead().ToByteArray();
        var inputs = Inputs();
        var stages = Compiler.Compile(model, inputs, 64 << 10, 3, microBatchCount: batches);
        var result = Enumerable.Range(0, batches).SelectMany(index =>
        {
            var slice = InferenceTensors.Slice(inputs, index, batches).ToArray();
            return Inference.Compare(model, stages, slice)["y"].AsTensor<float>().ToArray();
        });
        Assert.Equal(Samples.Select(i => -i), result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GatherCanSelectWithinOrBeforeTheSampleAxis(bool batchedPositions)
    {
        var model = Model("time_selection");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 4));
        var inputs = Inputs().ToList();
        int[] positions = batchedPositions ? [2, 1, 0, 3, 1] : [2, 2, 2, 2, 2];
        if (batchedPositions)
        {
            graph.Input.Add(Tensor("positions", 7, "batch", 1));
            inputs.Add(Input("positions", positions.Select(p => (long)p).ToArray(), 5, 1));
            var read = Op("GatherND", ["x", "positions"], "y");
            read.Attribute.Add(new AttributeProto { Name = "batch_dims", Type = AttributeProto.Types.AttributeType.Int, I = 1 });
            graph.Node.Add(read);
        }
        else
        {
            graph.Initializer.Add(new TensorProto { Name = "position", DataType = 7, Dims = { 1 }, Int64Data = { 2 } });
            graph.Node.Add(Op("Transpose", ["x"], "time_major"));
            graph.Node.Add(Op("GatherND", ["time_major", "position"], "y"));
        }
        graph.Output.Add(Tensor("y", 1, "batch"));
        byte[] source = model.ToByteArray();
        var plan = Compiler.Compile(source, inputs, 64 << 10, 1, microBatchCount: 3);
        var actual = Enumerable.Range(0, 3).SelectMany(index =>
        {
            var slice = InferenceTensors.Slice(inputs, index, 3).ToArray();
            return Inference.Compare(source, plan, slice)["y"].AsTensor<float>().ToArray();
        });
        Assert.Equal(positions.Select((position, row) => Samples[4 * row + position]), actual);
    }

    [Fact]
    public void FixedGatherCannotAddressAnyPartOfTheSampleAxis()
    {
        var model = Model("cross_row_selection");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 4));
        graph.Initializer.Add(new TensorProto
        {
            Name = "indices", DataType = 7, Dims = { 5, 1 }, Int64Data = { 4, 3, 2, 1, 0 }
        });
        graph.Node.Add(Op("GatherND", ["x", "indices"], "y"));
        graph.Output.Add(Tensor("y", 1, "batch", 4));
        byte[] source = model.ToByteArray();
        _ = Compiler.Compile(source, Inputs(), 64 << 10, 1);
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(source, Inputs(), 64 << 10, 1, microBatchCount: 3));
    }

    [Theory]
    [InlineData("changed-row")]
    [InlineData("read-other-rows")]
    [InlineData("ordinal-as-data")]
    public void RejectsMixedRowsWhenGathering(string fault)
    {
        var model = IndexedRead();
        var graph = model.Graph;
        if (fault == "read-other-rows")
        {
            var mean = Op("ReduceMean", ["x"], "global");
            mean.Attribute.Add(new AttributeProto { Name = "axes", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 0 } });
            graph.Node.Insert(0, mean);
            graph.Node.Insert(1, Op("Add", ["x", "global"], "mixed"));
            graph.Node.Single(n => n.OpType == "Neg").Input[0] = "mixed";
        }
        else
        {
            var first = graph.Node.Single(n => n.Output[0] == "first-coordinate");
            graph.Node.Insert(graph.Node.IndexOf(first), Op("Max", ["all-rows", "one"], "shifted"));
            if (fault == "changed-row") first.Input[0] = "shifted";
            else graph.Output.Add(Tensor("shifted", 7, "batch", 4));
        }
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), Inputs(), 64 << 10, 3, microBatchCount: 2));
    }

    [Theory]
    [InlineData("wrong-axis")]
    [InlineData("shifted")]
    [InlineData("exposed")]
    [InlineData("slice-batch")]
    public void RejectsUnprovenAddressingAndLocalOrdinalLeaks(string fault)
    {
        var model = Coordinates();
        var graph = model.Graph;
        switch (fault)
        {
            case "wrong-axis":
                var concat = graph.Node.Single(n => n.OpType == "Concat");
                concat.Input[0] = "second-coordinate";
                concat.Input[1] = "first-coordinate";
                break;
            case "shifted":
                // Preserve the advertised vector length. A shifted interval with
                // an unchanged end is already invalid during Range shape analysis.
                var interval = graph.Node.Single(n => n.OpType == "Range");
                graph.Node.Insert(graph.Node.IndexOf(interval), Op("Add", ["batch-count", "one"], "shifted-end"));
                interval.Input[0] = "one";
                interval.Input[1] = "shifted-end";
                break;
            case "exposed":
                graph.Output.Add(Tensor("ordinal", 7, "batch"));
                graph.ValueInfo.Clear();
                break;
            case "slice-batch":
                graph.Initializer.Add(new TensorProto { Name = "start", DataType = 7, Dims = { 1 }, Int64Data = { 0 } });
                graph.Initializer.Add(new TensorProto { Name = "stop", DataType = 7, Dims = { 1 }, Int64Data = { 3 } });
                graph.Node.Add(Op("Slice", ["y", "start", "stop"], "head"));
                graph.Output.Add(Tensor("head", 1, "batch", 4));
                break;
        }
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), Inputs(), 64 << 10, 3, microBatchCount: 2));
    }

    [Fact]
    public void ConditionalExpandOnlyAcceptsABatchIndependentSentinel()
    {
        var model = Model("conditional_shape");
        var graph = model.Graph;
        graph.Input.Add(Tensor("x", 1, "batch", 4));
        graph.Output.Add(Tensor("y", 1, "batch", 4));
        graph.Initializer.Add(new TensorProto { Name = "sentinel", DataType = 7, Int64Data = { -1 } });
        graph.Initializer.Add(new TensorProto { Name = "one", DataType = 7, Int64Data = { 1 } });
        graph.Initializer.Add(new TensorProto { Name = "value", DataType = 1, FloatData = { 42f } });
        graph.Node.Add(Op("Shape", ["x"], "shape"));
        graph.Node.Add(Op("Equal", ["shape", "sentinel"], "mask"));
        graph.Node.Add(Op("Where", ["mask", "one", "shape"], "pattern"));
        graph.Node.Add(Op("Expand", ["value", "pattern"], "y"));
        Assert.Single(Compiler.Compile(model.ToByteArray(), Inputs(), 64 << 10, 1, microBatchCount: 2));
        // A test for batch == 2 would succeed only in the smaller shard.
        graph.Initializer[0].Int64Data[0] = 2;
        Assert.Throws<NotSupportedException>(() => Compiler.Compile(model.ToByteArray(), Inputs(), 64 << 10, 1, microBatchCount: 2));
    }
}
