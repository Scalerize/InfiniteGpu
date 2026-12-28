using Google.Protobuf;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Formats.Onnx;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class PortableOptimizerTests
{
    private const float Alpha = .8125f, Beta = .9375f, Epsilon = .000125f, Norm = .0625f, Post = .03125f;
    private const double Rate = .125;

    [Theory]
    [InlineData("Adagrad", false)]
    [InlineData("Momentum", false)]
    [InlineData("Momentum", true)]
    [InlineData("Adam", false)]
    public void ExplicitStateSurvivesRepartitioningAcrossSteps(string operation, bool nesterov)
    {
        var model = Graph(operation, nesterov);
        var source = model.ToByteArray();
        using var stream = new MemoryStream(source);
        var profile = new OnnxSignatureReader(stream, default).Read().KernelProfile;
        Assert.Equal(GraphRequirements.Inspect(model), profile);
        Assert.True((profile!.Operators & KernelProfileDto.SpecializedShapes) != 0);

        var executable = PortableKernels.Lower(model, default);
        Assert.Same(executable, PortableKernels.Lower(executable, default));
        Assert.All(executable.Graph.Node, op => Assert.Empty(op.Domain));
        Assert.Equal(source, model.ToByteArray());
        var admission = new ExecutionAdmission(source, 1 << 20, 1 << 20, default);
        var rows = Enumerable.Range(0, 15).Select(i => new State(i / 32d - .25, .15625, .375)).ToArray();
        for (long step = 0; step < 4; ++step)
        {
            double[] gradient = rows.Select((v, i) => (2 * step - i) / 32d).ToArray();
            List<NamedOnnxValue> data =
            [
                Input("rate", new[] { (float)Rate }), Input("step", new[] { step }),
                Input("x", rows.Select(r => r.X).ToArray(), 5, 3), Input("g", gradient, 5, 3)
            ];
            if (operation != "Adagrad") data.Add(Input("v", rows.Select(r => r.V).ToArray(), 5, 3));
            if (operation != "Momentum") data.Add(Input("h", rows.Select(r => r.H).ToArray(), 5, 3));
            var feeds = data.ToArray();
            var peak = admission.Verify(feeds, default);
            var expected = rows.Select((r, i) => r.Apply(operation, nesterov, gradient[i], step)).ToArray();
            var direct = Inference.Run(admission.Executable, feeds);
            admission.VerifyOutputs(direct.Values.Select(v => InferenceTensors.Copy(v, 1 << 20)).ToArray());
            if (step == 0)
                Assert.Throws<InsufficientMemoryException>(() =>
                    new ExecutionAdmission(source, peak - 1, 1 << 20, default).Verify(feeds, default));

            int width = step % 2 == 0 ? 2 : 3;
            var stages = Compiler.Compile(source, feeds, 1 << 20, width);
            Assert.Equal(width, stages.Count);
            var output = Inference.Compare(admission.Executable, stages, feeds);
            var values = output["X"].AsTensor<double>();
            for (int i = 0; i < rows.Length; i++)
            {
                double v = operation == "Adagrad" ? rows[i].V : output["V"].AsTensor<double>().GetValue(i);
                double h = operation == "Momentum" ? rows[i].H : output["H"].AsTensor<double>().GetValue(i);
                rows[i] = new State(values.GetValue(i), v, h);
                Assert.InRange(Math.Abs(expected[i].X - rows[i].X), 0, 1e-11);
                Assert.InRange(Math.Abs(expected[i].V - v), 0, 1e-11);
                Assert.InRange(Math.Abs(expected[i].H - h), 0, 1e-11);
            }
        }
    }

    private readonly record struct State(double X, double V, double H)
    {
        internal State Apply(string operation, bool nesterov, double gradient, long step)
        {
            double g = gradient + Norm * X;
            if (operation == "Adagrad")
            {
                double square = H + g * g;
                return new(X - Rate / (1 + step * .125) * g / (Math.Sqrt(square) + Epsilon), V, square);
            }
            if (operation == "Momentum")
            {
                double moment = Alpha * V + (step > 0 ? Beta : 1) * g;
                return new(X - Rate * (nesterov ? g + Alpha * moment : moment), moment, H);
            }

            double v = Alpha * V + (1 - Alpha) * g;
            double h = Beta * H + (1 - Beta) * g * g;
            double rate = step == 0 ? Rate :
                Rate * Math.Sqrt(1 - Math.Pow(Beta, step)) / (1 - Math.Pow(Alpha, step));
            return new((1 - Post) * (X - rate * v / (Math.Sqrt(h) + Epsilon)), v, h);
        }
    }

    [Theory]
    [InlineData("inputs")]
    [InlineData("outputs")]
    [InlineData("type")]
    [InlineData("scalar")]
    [InlineData("shape")]
    [InlineData("option")]
    [InlineData("mode")]
    [InlineData("attribute-type")]
    [InlineData("upload")]
    [InlineData("version")]
    public void MalformedOrUnrecognizedUpdatesAreNeverPassedToTheRuntime(string invalid)
    {
        var model = Graph("Momentum", false);
        var node = model.Graph.Node.Single();
        switch (invalid)
        {
            case "inputs": node.Input.RemoveAt(2); break;
            case "outputs": node.Output.RemoveAt(0); break;
            case "type": model.Graph.Input[2].Type.TensorType.ElemType = 1; break;
            case "scalar": model.Graph.Input[0] = Tensor("rate", 1, 1); break;
            case "shape": model.Graph.Input[4] = Tensor("v", 11, "other", 3); break;
            case "option": node.Attribute.Add(OnnxExpression.Integer("extra", 1)); break;
            case "mode": node.Attribute.Single(a => a.Name == "mode").S = ByteString.CopyFromUtf8("sgd"); break;
            case "attribute-type": node.Attribute[0] = OnnxExpression.Integer("alpha", 1); break;
            case "upload": node.OpType = "Other"; break;
            case "version": model.OpsetImport[0].Version = 2; break;
        }
        Exception? error = Record.Exception(() => new ExecutionAdmission(model.ToByteArray(), 1 << 20, 1 << 20, default));
        Assert.True(error is NotSupportedException or InvalidDataException, error?.ToString() ?? "Accepted malformed update");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void VariadicAdamPreservesPrecisionAndResolvesTheSchemaDefaultForEpsilon(bool explicitEpsilon)
    {
        var model = Model("two-parameter-update");
        model.OpsetImport.Add(new OperatorSetIdProto { Domain = PortableOptimizers.Domain, Version = 1 });
        var graph = model.Graph;
        var rate = Op("Constant", [], "rate");
        rate.Attribute.Add(new AttributeProto { Name = "value_float", Type = AttributeProto.Types.AttributeType.Float, F = .125f });
        var step = Op("Constant", [], "step");
        step.Attribute.Add(OnnxExpression.Value(new TensorProto { DataType = 7, Int64Data = { 0 } }));
        graph.Node.Add(rate);
        graph.Node.Add(step);

        const float epsilon = .01f;
        string[] ports = ["xf", "xd", "gf", "gd", "vf", "vd", "hf", "hd"];
        foreach (string port in ports)
            graph.Input.Add(port.EndsWith('f') ? Tensor(port, 1, 1) : Tensor(port, 11, 2));
        foreach (string port in new[] { "Xf", "Xd", "Vf", "Vd", "Hf", "Hd" })
            graph.Output.Add(port.EndsWith('f') ? Tensor(port, 1, 1) : Tensor(port, 11, 2));
        var adam = Op("Adam", ["rate", "step", .. ports], graph.Output.Select(item => item.Name).ToArray());
        adam.Domain = PortableOptimizers.Domain;
        if (explicitEpsilon)
            adam.Attribute.Add(new AttributeProto { Name = "epsilon", Type = AttributeProto.Types.AttributeType.Float, F = epsilon });
        graph.Node.Add(adam);

        NamedOnnxValue[] data =
        [
            Input("xf", new float[] { 1 }, 1), Input("xd", new double[] { 2, 4 }, 2),
            Input("gf", new float[] { -1 }, 1), Input("gd", new double[] { 1, -3 }, 2),
            Input("vf", new float[] { 2 }, 1), Input("vd", new double[] { 3, 5 }, 2),
            Input("hf", new float[] { .5f }, 1), Input("hd", new double[] { 1, 4 }, 2)
        ];
        var source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, 1 << 20, 1 << 20, default);
        admission.Verify(data, default);
        var plan = Compiler.Compile(source, data, 1 << 20, 2);
        var actual = Inference.Compare(admission.Executable, plan, data);
        double Update(double x, double g, double v, double h)
        {
            double a = .9f, b = .999f;
            double m = a * v + (1 - a) * g;
            double divisor = Math.Sqrt(b * h + (1 - b) * g * g) + (explicitEpsilon ? epsilon : 1e-6f);
            return x - .125 * m / divisor;
        }
        Assert.InRange(Math.Abs(Update(1, -1, 2, .5) - actual["Xf"].AsTensor<float>()[0]), 0, 1e-6);
        Assert.InRange(Math.Abs(Update(2, 1, 3, 1) - actual["Xd"].AsTensor<double>()[0]), 0, 1e-12);
        Assert.InRange(Math.Abs(Update(4, -3, 5, 4) - actual["Xd"].AsTensor<double>()[1]), 0, 1e-12);
    }

    private static ModelProto Graph(string operation, bool nesterov)
    {
        var model = Model("update");
        model.OpsetImport[0] = new OperatorSetIdProto { Domain = PortableOptimizers.Domain, Version = 1 };
        var graph = model.Graph;
        graph.Input.Add(Tensor("rate", 1));
        graph.Input.Add(Tensor("step", 7));
        graph.Input.Add(Tensor("x", 11, "rows", 3));
        graph.Input.Add(Tensor("g", 11, "rows", 3));
        graph.Output.Add(Tensor("X", 11, "rows", 3));
        if (operation != "Adagrad")
        {
            graph.Input.Add(Tensor("v", 11, "rows", 3));
            graph.Output.Add(Tensor("V", 11, "rows", 3));
        }
        if (operation != "Momentum")
        {
            graph.Input.Add(Tensor("h", 11, "rows", 3));
            graph.Output.Add(Tensor("H", 11, "rows", 3));
        }
        var update = Op(operation, graph.Input.Select(x => x.Name).ToArray(), graph.Output.Select(x => x.Name).ToArray());
        update.Domain = PortableOptimizers.Domain;
        void Value(string key, float value) => update.Attribute.Add(new AttributeProto
            { Name = key, F = value, Type = AttributeProto.Types.AttributeType.Float });
        Value("norm_coefficient", Norm);
        if (operation != "Adagrad")
        {
            Value("alpha", Alpha);
            Value("beta", Beta);
        }
        else Value("decay_factor", .125f);
        if (operation != "Momentum") Value("epsilon", Epsilon);
        else update.Attribute.Add(new AttributeProto { Name = "mode", Type = AttributeProto.Types.AttributeType.String,
            S = ByteString.CopyFromUtf8(nesterov ? "nesterov" : "standard") });
        if (operation == "Adam") Value("norm_coefficient_post", Post);
        graph.Node.Add(update);
        return model;
    }
}
