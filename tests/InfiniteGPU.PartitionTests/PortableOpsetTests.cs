using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PortableOpsetTests
{
    private static AttributeProto Int(string name, long value) =>
        new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };

    private static ModelProto Sample(int type = 1, int target = 1)
    {
        var model = Model();
        model.OpsetImport[0].Version = 22;
        model.Graph.Input.Add(Tensor("p", type, "batch", 4));
        model.Graph.Output.Add(Tensor("sample", target, "batch", 4));
        var node = Op("Bernoulli", ["p"], "sample");
        node.Attribute.Add(Int("dtype", target));
        node.Attribute.Add(new AttributeProto { Name = "seed", Type = AttributeProto.Types.AttributeType.Float, F = 0 });
        model.Graph.Node.Add(node);
        return model;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(11, 1)]
    [InlineData(1, 11)]
    [InlineData(1, 9)]
    public void ProbabilitiesAtBothEndsAndDrawsArePreserved(int type, int target)
    {
        var model = Sample(type, target);
        var original = model.ToByteArray();
        var compatible = PortableKernels.Lower(model, default);
        Assert.Equal(original, model.ToByteArray());
        Assert.Same(compatible, PortableKernels.Lower(compatible, default));
        Assert.Equal(21, compatible.OpsetImport.Single().Version);
        Assert.Equal("RandomUniformLike", compatible.Graph.Node[0].OpType);
        Assert.True(compatible.Graph.Node[0].Attribute.Single(a => a.Name == "seed").HasF);
        var values = Enumerable.Range(0, 2048).Select(i => (i % 4) switch
            { 0 => 0f, 1 => 1f, 2 => .125f, _ => .875f }).ToArray();
        NamedOnnxValue[] data = [type == 1 ? Input("p", values, 512, 4)
            : Input("p", Array.ConvertAll(values, x => (double)x), 512, 4)];
        var admission = new ExecutionAdmission(original, 1 << 20, 1 << 20, default);
        admission.Verify(data, default);
        Assert.Equal(compatible.ToByteArray(), admission.Executable);
        var result = Inference.Run(admission.Executable, data)["sample"];
        admission.VerifyOutputs([InferenceTensors.Copy(result, 1 << 20)]);
        int low = 0, high = 0;
        for (int i = 0; i < values.Length; i++)
        {
            double sample = target switch
            {
                1 => result.AsTensor<float>().GetValue(i),
                11 => result.AsTensor<double>().GetValue(i),
                _ => result.AsTensor<bool>().GetValue(i) ? 1 : 0
            };
            Assert.True(sample is 0 or 1);
            if (i % 4 < 2) Assert.Equal(values[i], sample);
            if (i % 4 == 2) low += (int)sample;
            if (i % 4 == 3) high += (int)sample;
        }
        Assert.InRange(low, 10, 160);
        Assert.InRange(high, 352, 502);
        var layouts = TensorLayout.ReadInputs(data);
        var graph = new OnnxGraph(model, layouts, new OnnxWeights(null), default);
        Assert.Throws<NotSupportedException>(() => MicroBatches.Inspect(graph, layouts, true));
    }

    [Theory]
    [InlineData(18, 18)]
    [InlineData(22, 21)]
    public void MaxRoiPoolKeepsTheOriginalFp32Contract(int version, int compatibleVersion)
    {
        var model = Model();
        model.OpsetImport[0].Version = version;
        model.Graph.Input.Add(Tensor("x", 1, 1, 1, 2, 2));
        model.Graph.Input.Add(Tensor("boxes", 1, 1, 5));
        model.Graph.Output.Add(Tensor("y", 1, 1, 1, 1, 1));
        var node = Op("MaxRoiPool", ["x", "boxes"], "y");
        node.Attribute.Add(new AttributeProto
        {
            Name = "pooled_shape", Type = AttributeProto.Types.AttributeType.Ints, Ints = { 1, 1 }
        });
        model.Graph.Node.Add(node);
        var source = model.ToByteArray();
        var compatible = PortableKernels.Lower(model, default);
        Assert.Equal(compatibleVersion, compatible.OpsetImport.Single().Version);
        Assert.Equal(source, model.ToByteArray());
        var admission = new ExecutionAdmission(source, 1 << 20, 1 << 20, default);
        NamedOnnxValue[] data = [Input("x", new[] { 1f, 4f, 2f, 3f }, 1, 1, 2, 2),
            Input("boxes", new[] { 0f, 0, 0, 1, 1 }, 1, 5)];
        admission.Verify(data, default);
        Assert.Equal(compatible.ToByteArray(), admission.Executable);
        var values = Inference.Run(admission.Executable, data)["y"];
        Assert.Equal(4f, Assert.Single(values.AsTensor<float>()));
        admission.VerifyOutputs([InferenceTensors.Copy(values, 1 << 20)]);
    }

    private static ModelProto Roi(int ratio)
    {
        var model = Model();
        model.OpsetImport[0].Version = 22;
        model.Graph.Input.Add(Tensor("x", 1, 1, 1, 8, 8));
        model.Graph.Input.Add(Tensor("boxes", 1, 1, 4));
        model.Graph.Input.Add(Tensor("ids", 7, 1));
        var node = Op("RoiAlign", ["x", "boxes", "ids"], "y");
        node.Attribute.Add([Int("output_height", 2), Int("output_width", 2), Int("sampling_ratio", ratio)]);
        model.Graph.Node.Add(node);
        model.Graph.Output.Add(Tensor("y", 1, 1, 1, 2, 2));
        return model;
    }

    private static NamedOnnxValue[] Data(float upper, long index = 0) =>
        [Input("x", Enumerable.Range(0, 64).Select(x => (float)x).ToArray(), 1, 1, 8, 8),
         Input("boxes", new[] { 0f, 0, upper, upper }, 1, 4), Input("ids", new[] { index }, 1)];

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void RegionInterpolationIsEquivalentAndItsWorkspaceIsBudgeted(int ratio)
    {
        var model = Roi(ratio);
        var source = model.ToByteArray();
        var compatible = PortableKernels.Lower(model, default);
        Assert.Equal(21, compatible.OpsetImport.Single().Version);
        Assert.Equal(source, model.ToByteArray());
        var data = Data(6);
        var admission = new ExecutionAdmission(source, 1 << 20, 1 << 20, default);
        long peak = admission.Verify(data, default);
        Assert.True(peak >= 2 * 2 * 4 * (4 * sizeof(long) + 4 * sizeof(float)));
        var values = Inference.Run(admission.Executable, data)["y"];
        Assert.Equal([9f, 12f, 33f, 36f], values.AsTensor<float>().ToArray());
        admission.VerifyOutputs([InferenceTensors.Copy(values, 1 << 20)]);
        if (ratio == 0)
        {
            Assert.Throws<InsufficientMemoryException>(() => admission.Verify(Data(4096), default));
            Assert.Throws<NotSupportedException>(() => admission.Verify(Data(float.NaN), default));
        }
        else Assert.Equal(peak, admission.Verify(Data(4096), default));
        Assert.Throws<InvalidOperationException>(() => admission.Verify(Data(6, 1), default));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("foreign")]
    [InlineData("nested")]
    [InlineData("changed")]
    [InlineData("bfloat")]
    [InlineData("unresolved")]
    public void AModelWideConversionNeedsProofForEveryAffectedNode(string change)
    {
        var model = Roi(2);
        switch (change)
        {
            case "unknown": model.Graph.Node.Add(Op("Imaginary", ["x"], "unused")); break;
            case "foreign": model.Graph.Node[0].Domain = "private"; break;
            case "nested": model.Graph.Node[0].Attribute.Add(new AttributeProto { Name = "body", G = new GraphProto() }); break;
            case "changed":
                model.OpsetImport[0].Version = 23;
                model.Graph.Node.Add(PortableKernels.Cast("", "x", "unused", 6));
                break;
            case "bfloat":
                foreach (var port in model.Graph.Input.Take(2).Append(model.Graph.Output[0])) port.Type.TensorType.ElemType = 16;
                break;
            case "unresolved": model.Graph.Input.RemoveAt(1); break;
        }
        Assert.Equal(model.OpsetImport[0].Version, PortableKernels.Lower(model, default).OpsetImport[0].Version);
    }
}
