using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.Onnx.Graph;
using InfiniteGPU.TestHost;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Attr = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed class GradientTests
{
    private const string Domain = "ai.onnx.preview.training";

    [Fact]
    public void NamedObjectiveUsesTheSubstitutedPointAndIndependentPartialDerivatives()
    {
        var schema = Assert.IsType<LibrarySchema>(LibrarySchemas.Standard.Onnx(new(Domain, "Gradient", 1)));
        Assert.Equal("Program_Gradient", OnnxOperations.AdapterName(schema));
        var proof = new SignatureEvidence();
        proof.Verify(schema, () =>
        {
            var engine = proof.For(schema);
            foreach (var sample in new[]
            {
                (First: "x", Second: "z", Both: true, Expected: new[] { 10f, 7f, 2f }),
                (First: "p", Second: "z", Both: false, Expected: new[] { 10f, -5f }),
                (First: "z", Second: "z", Both: true, Expected: new[] { 10f, 9f, 3f })
            })
            {
                var model = Objective(sample.First, sample.Second, sample.Both);
                byte[] original = model.ToByteArray();
                var graph = Parse(model);
                Assert.Equal(original, model.ToByteArray());
                Assert.All(graph.Nodes, step => Assert.Equal("", step.Operator.Domain));
                var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(graph, 1 << 20, default));
                var compiled = Assert.IsType<ModelProto>(RegionExecutable.Build(graph, binding, default));
                Assert.Equal(model.Graph.Output.Select(p => p.Name), compiled.Graph.Output.Select(p => p.Name));
                byte[][] data = binding.Inputs.Select(port => BitConverter.GetBytes(port.Name switch
                {
                    "x" => 2f, "z" => 3f, "p" => -4f,
                    _ => Assert.Single(port.Dense!.FloatData)
                })).ToArray();
                var output = engine.Execute(binding.Program, data, default, default).Tensors;
                Assert.Equal(sample.Expected, output.Select(y => Assert.Single(MemoryMarshal.Cast<byte, float>(y).ToArray())));
            }
        });
        proof.Complete(nameof(GradientTests));
    }

    [Fact]
    public void SubstitutedNonlinearForwardValuesAreRecomputed()
    {
        var model = Objective("p", "z", false);
        var graph = model.Graph;
        graph.Node.RemoveAt(0);
        graph.Node[1] = Op("Exp", ["product"], "loss");
        var outputs = Evaluate(model, [2], [3], [-.5f]);
        Assert.InRange(MathF.Abs(MathF.Exp(6) - outputs[0][0]), 0, 1e-4f);
        Assert.InRange(MathF.Abs(3 * MathF.Exp(-1.5f) - outputs[1][0]), 0, 1e-6f);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void VectorInputsProduceFullSizeGradientsOfAScalarObjective(bool broadcast)
    {
        var model = Objective("x", "z", true);
        var graph = model.Graph;
        graph.Input[0] = Port("x", 4);
        if (!broadcast) graph.Input[1] = Port("z", 4);
        graph.Output[1] = Port("dx", 4);
        if (!broadcast) graph.Output[2] = Port("dz", 4);
        graph.Node[2].Output[0] = "terms";
        var sum = Op("ReduceSum", ["terms"], "loss");
        sum.Attribute.Add(new AttributeProto { Name = "keepdims", Type = Attr.Int, I = 0 });
        graph.Node.Insert(3, sum);
        var outputs = Evaluate(model, [1, -2, 0, 3], broadcast ? [4] : [4, 5, 6, 7]);
        Assert.Equal(new float[] { broadcast ? 22 : 29 }, outputs[0]);
        Assert.Equal<float>(broadcast ? [6, 0, 4, 10] : [6, 1, 6, 13], outputs[1]);
        Assert.Equal<float>(broadcast ? [2] : [1, -2, 0, 3], outputs[2]);
    }

    [Fact]
    public void SpatialGradientPropagatesThroughComputedConvolutionInputs()
    {
        var model = Objective("x", "z", true);
        var graph = model.Graph;
        graph.Input[0] = Port("x", 1, 1, 4);
        graph.Input[1] = Port("z", 1, 1, 2);
        graph.Output[1] = Port("dx", 1, 1, 4);
        graph.Output[2] = Port("dz", 1, 1, 2);
        graph.Node[0] = Op("Add", ["x", "x"], "doubled");
        graph.Node[1] = Op("Conv", ["doubled", "z"], "terms");
        graph.Node[2] = Op("ReduceSum", ["terms"], "loss");
        graph.Node[2].Attribute.Add(new AttributeProto { Name = "keepdims", Type = Attr.Int, I = 0 });
        var outputs = Evaluate(model, [1, 2, 3, 4], [2, -1]);
        Assert.Equal(new float[] { 6 }, outputs[0]);
        Assert.Equal(new float[] { 4, 2, 2, -2 }, outputs[1]);
        Assert.Equal(new float[] { 12, 18 }, outputs[2]);
    }

    [Theory]
    [InlineData("square", 4f)]
    [InlineData("p", -4f)]
    [InlineData("z", 3f)]
    public void InternalBoundaryStopsDifferentiationAtTheNamedTensor(string actual, float partial)
    {
        var model = InternalBoundary(actual);
        var outputs = actual == "p" ? Evaluate(model, [2], [3], [-4]) : Evaluate(model, [2], [3]);
        Assert.Equal(new float[] { 12 }, outputs[0]);
        Assert.Equal(new float[] { 3 }, outputs[1]);
        Assert.Equal(new float[] { partial }, outputs[2]);
    }

    [Theory]
    [InlineData("dependent")]
    [InlineData("type")]
    [InlineData("shape")]
    [InlineData("annotation")]
    [InlineData("cycle")]
    public void InternalBoundaryNeedsAProvenIndependentDefinition(string defect)
    {
        var model = InternalBoundary("p");
        var graph = model.Graph;
        switch (defect)
        {
            case "dependent": graph.Node[0].Input[0] = "z"; break;
            case "type": graph.Input[0].Type.TensorType.ElemType = 7; break;
            case "shape": graph.Input[0] = Port("x", 3); break;
            case "annotation": graph.ValueInfo.Add(Port("square", 5)); break;
            case "cycle": graph.Node[0].Input[1] = "square"; break;
        }
        var error = Record.Exception(() => Parse(model));
        Assert.True(error is InvalidDataException or NotSupportedException, error?.ToString() ?? defect);
    }

    private static ModelProto InternalBoundary(string actual)
    {
        var model = Objective(actual, "z", true);
        var graph = model.Graph;
        graph.Node.RemoveAt(1);
        graph.Node[1] = Op("Mul", ["square", "z"], "loss");
        graph.Node[2].Attribute[0].Strings[0] = Text("square");
        return model;
    }

    [Theory]
    [InlineData("overlap")]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("unknown")]
    [InlineData("malformed")]
    [InlineData("shape")]
    [InlineData("vector")]
    [InlineData("type")]
    [InlineData("version")]
    [InlineData("later")]
    [InlineData("nested")]
    public void IncompleteOrAmbiguousClosuresAreNotAdmitted(string mode)
    {
        var model = Objective("p", "z", false);
        var graph = model.Graph;
        var derivative = graph.Node[^1];
        switch (mode)
        {
            case "overlap": derivative.Attribute[2].Strings[0] = Text("x"); break;
            case "missing": derivative.Attribute.RemoveAt(2); derivative.Input.RemoveAt(1); break;
            case "extra": derivative.Attribute.Add(new AttributeProto { Name = "unused", Type = Attr.Int, I = 0 }); break;
            case "unknown": derivative.Attribute[1].S = Text("elsewhere"); break;
            case "malformed": derivative.Attribute[1].S = ByteString.CopyFrom(0xc0, 0x80); break;
            case "shape": graph.Input[2] = Port("p", 8); break;
            case "vector": graph.Input[0] = Port("x", 2); graph.Input[2] = Port("p", 2); break;
            case "type": graph.Input[2].Type.TensorType.ElemType = 6; break;
            case "version": model.OpsetImport[1].Version = 2; break;
            case "later": graph.Node.RemoveAt(3); graph.Node.Insert(0, derivative); break;
            case "nested":
                var another = derivative.Clone();
                another.Output[0] = "ddx";
                another.Attribute[1].S = Text("dx");
                graph.Node.Add(another);
                graph.Output.Add(Port("ddx"));
                break;
        }
        var error = Record.Exception(() => Parse(model));
        Assert.True(error is InvalidDataException or NotSupportedException, error?.ToString() ?? mode);
    }

    private static float[][] Evaluate(ModelProto source, params float[][] inputs)
    {
        var lowered = Parse(source).Model;
        using var options = new SessionOptions { InterOpNumThreads = 1, IntraOpNumThreads = 1 };
        using var session = new InferenceSession(lowered.ToByteArray(), options);
        var feeds = source.Graph.Input.Select((port, i) => NamedOnnxValue.CreateFromTensor(port.Name,
            new Microsoft.ML.OnnxRuntime.Tensors.DenseTensor<float>(inputs[i],
                port.Type.TensorType.Shape.Dim.Select(d => (int)d.DimValue).ToArray()))).ToArray();
        using var outputs = session.Run(feeds);
        return outputs.Select(o => o.AsTensor<float>().ToArray()).ToArray();
    }

    private static OnnxGraph Parse(ModelProto model) =>
        new(model, new Dictionary<string, TensorLayout>(), new(null), default);

    private static ByteString Text(string value) => ByteString.CopyFromUtf8(value);
    private static NodeProto Op(string name, string[] inputs, string output) =>
        new() { OpType = name, Input = { inputs }, Output = { output } };
    private static ValueInfoProto Port(string name, params int[] shape)
    {
        var tensor = new TypeProto.Types.Tensor { ElemType = 1, Shape = new() };
        foreach (int d in shape) tensor.Shape.Dim.Add(new TensorShapeProto.Types.Dimension { DimValue = d });
        return new() { Name = name, Type = new() { TensorType = tensor } };
    }

    private static ModelProto Objective(string first, string second, bool both)
    {
        var call = Op("Gradient", [first, second], "dx");
        call.Domain = Domain;
        call.Attribute.Add(new AttributeProto { Name = "xs", Type = Attr.Strings, Strings = { Text("x") } });
        call.Attribute.Add(new AttributeProto { Name = "y", Type = Attr.String, S = Text("loss") });
        var graph = new GraphProto
        {
            Name = "objective",
            Input = { Port("x"), Port("z") }, Output = { Port("loss"), Port("dx") },
            Node = { Op("Mul", ["x", "x"], "square"), Op("Mul", ["x", "z"], "product"),
                Op("Add", ["square", "product"], "loss"), call }
        };
        if (first == "p") graph.Input.Add(Port("p"));
        if (both)
        {
            call.Attribute[0].Strings.Add(Text("z"));
            call.Output.Add("dz");
            graph.Output.Add(Port("dz"));
        }
        else call.Attribute.Add(new AttributeProto { Name = "zs", Type = Attr.Strings, Strings = { Text("z") } });
        return new ModelProto
        {
            IrVersion = 9, Graph = graph, OpsetImport = { new OperatorSetIdProto { Version = 18 },
                new OperatorSetIdProto { Domain = Domain, Version = 1 } }
        };
    }
}
