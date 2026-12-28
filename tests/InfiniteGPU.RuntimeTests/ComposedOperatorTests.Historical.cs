using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.Onnx.Graph;
using InfiniteGPU.TestHost;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class ComposedOperatorTests
{
    [Fact]
    public void HistoricalGraphsAreConvertedWithoutChangingTheOriginalOpset()
    {
        var proof = new SignatureEvidence();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        int count = 0;
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (OnnxOperations.AdapterName(schema) != "Conversion_" + schema.Name) continue;
            count++;
            proof.Verify(schema, () =>
            {
                Assert.True(schema.Deprecated);
                Assert.Null(OnnxOperations.Kind(schema));
                var (sample, reference) = Historical(schema);
                var input = sample.Model;
                var original = input.ToByteArray();
                var graph = new OnnxGraph(input, new Dictionary<string, TensorLayout>(), new(null), default);
                Assert.Equal(original, input.ToByteArray());
                Assert.Equal(input.OpsetImport, graph.Model.OpsetImport);
                Assert.DoesNotContain(graph.Nodes, step => step.Operator.Name == schema.Name);
                var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(graph, 1 << 20, default));
                Assert.Equal(sample.Inputs.Length, binding.Program.InputCount);
                var emitted = Assert.IsType<ModelProto>(RegionExecutable.Build(graph, binding, default));
                Assert.Equal(input.Graph.Output.Select(p => p.Name), emitted.Graph.Output.Select(p => p.Name));
                var result = proof.For(schema).Execute(binding.Program, sample.Inputs, default, default).Tensors;
                Assert.Equal(sample.Expected.Length, result.Length);
                for (int i = 0; i < result.Length; ++i)
                {
                    int type = input.Graph.Output[i].Type.TensorType.ElemType;
                    Compare(sample.Expected[i], result[i], type);
                    Compare(OnnxRevisionTests.RunOriginal(reference, binding.Program, sample.Inputs, options, i),
                        result[i], type);
                }

                var malformed = input.Clone();
                malformed.Graph.Node[0].Attribute.Add(Integer("unrecognized_parameter", 1));
                var failure = Record.Exception(() => new OnnxGraph(malformed, new Dictionary<string, TensorLayout>(),
                    new(null), default));
                Assert.True(failure is InvalidDataException or NotSupportedException);
            });
        }
        proof.Complete(nameof(HistoricalGraphsAreConvertedWithoutChangingTheOriginalOpset));
        Assert.Equal(5, count);
    }

    private static (Example Sample, ModelProto Reference) Historical(LibrarySchema schema)
    {
        if (schema.Domain == "ai.onnx.ml")
        {
            var sample = Trees(schema);
            var prior = sample.Model.Clone();
            prior.OpsetImport.Single(o => o.Domain == schema.Domain).Version = 3;
            return (sample, prior);
        }
        var model = new ModelProto
        {
            IrVersion = 9, OpsetImport = { new OperatorSetIdProto { Version = schema.Since!.Value } },
            Graph = new GraphProto { Name = "converted" }
        };
        var graph = model.Graph;
        var node = new NodeProto { OpType = schema.Name, Input = { "x" }, Output = { "result" } };
        graph.Node.Add(node);
        ModelProto reference;
        switch (schema.Name)
        {
            case "Scatter":
                graph.Input.Add([Port("x", 1, 2, 3), Port("ids", 7, 2, 2), Port("updates", 1, 2, 2)]);
                graph.Output.Add(Port("result", 1, 2, 3));
                node.Input.Add(["ids", "updates"]);
                node.Attribute.Add(Integer("axis", 1));
                reference = model.Clone();
                reference.Graph.Node[0].OpType = "ScatterElements";
                return (new(model, [Floats(1, 2, 3, 4, 5, 6), Longs(2, 0, 0, 1), Floats(-1, -2, -3, -4)],
                    [Floats(-2, 2, -1, -3, -4, 6)]), reference);
            case "Upsample":
                graph.Input.Add(Port("x", 1, 1, 1, 2, 2));
                graph.Output.Add(Port("result", 1, 1, 1, 4, 4));
                node.Input.Add("scales");
                graph.Initializer.Add(new TensorProto
                    { Name = "scales", DataType = 1, Dims = { 4 }, FloatData = { 1f, 1f, 2f, 2f } });
                reference = model.Clone();
                reference.OpsetImport[0].Version = 9;
                return (new(model, [Floats(1, 2, 3, 4)], [Floats(1, 1, 2, 2, 1, 1, 2, 2, 3, 3, 4, 4, 3, 3, 4, 4)]), reference);
            case "GroupNormalization":
                graph.Input.Add([Port("x", 1, 1, 4, 2), Port("scale", 1, 2), Port("bias", 1, 2)]);
                graph.Output.Add(Port("result", 1, 1, 4, 2));
                node.Input.Add(["scale", "bias"]);
                node.Attribute.Add(Integer("num_groups", 2));
                reference = model.Clone();
                reference.OpsetImport[0].Version = 21;
                reference.Graph.Initializer.Add(new TensorProto
                    { Name = "groups", DataType = 7, Dims = { 4 }, Int64Data = { 0, 0, 1, 1 } });
                // Independent revision-21 oracle with explicit per-channel scale and bias.
                var modern = reference.Graph.Node[0];
                foreach (string affine in new[] { "scale", "bias" })
                {
                    reference.Graph.Node.Insert(0, new NodeProto
                        { OpType = "Gather", Input = { affine, "groups" }, Output = { affine + "_c" } });
                    modern.Input[affine == "scale" ? 1 : 2] = affine + "_c";
                }
                float f = 1f / MathF.Sqrt(1.00001f);
                return (new(model, [Floats(1, 3, 3, 1, 0, -2, 0, -2), Floats(2, 3), Floats(1, -1)],
                    [Floats(1 - 2 * f, 1 + 2 * f, 1 + 2 * f, 1 - 2 * f,
                        3 * f - 1, -3 * f - 1, 3 * f - 1, -3 * f - 1)]), reference);
            default: throw new InvalidDataException();
        }
    }
}
