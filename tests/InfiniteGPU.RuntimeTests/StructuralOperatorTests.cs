using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using InfiniteGPU.Formats.Onnx.Graph;
using InfiniteGPU.Runtime;
using InfiniteGPU.TestHost;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using Xunit.Abstractions;
using Field = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class StructuralOperatorTests(ITestOutputHelper log)
{
    private static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    private static ValueInfoProto FloatPort(string name, params int[] shape)
    {
        var tensor = new TypeProto.Types.Tensor { ElemType = 1, Shape = new() };
        foreach (var size in shape) tensor.Shape.Dim.Add(new TensorShapeProto.Types.Dimension { DimValue = size });
        return new() { Name = name, Type = new() { TensorType = tensor } };
    }

    private static NodeProto Op(string name, string output, params string[] operands) =>
        new() { OpType = name, Input = { operands }, Output = { output } };

    private static AttributeProto Int(string name, long value) => new() { Name = name, Type = Field.Int, I = value };

    private static ModelProto Model(int version) => new()
    {
        IrVersion = 9, OpsetImport = { new OperatorSetIdProto { Version = version } },
        Graph = new GraphProto
        {
            Name = "containers",
            Input = { FloatPort("x", 2), FloatPort("b", 2) }, Output = { FloatPort("out", 2) }
        }
    };

    private static void Index(GraphProto graph, string name, long value) =>
        graph.Initializer.Add(new TensorProto { DataType = 7, Name = name, Int64Data = { value } });

    [Fact]
    public void EveryStructuralAdapterReachesARealDenseProgram()
    {
        var proof = new SignatureEvidence();
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        int covered = 0;
        foreach (var schema in LibrarySchemas.Standard.EnumerateSignatures())
        {
            if (OnnxOperations.AdapterName(schema)?.StartsWith("Structure_", StringComparison.Ordinal) != true) continue;
            proof.Verify(schema, () =>
            {
                var engine = proof.For(schema);
                foreach (var (source, expected) in Examples(schema.Name, schema.Since!.Value))
                {
                    log.WriteLine("{0} v{1}, opset {2}", schema.Name, schema.Since, source.OpsetImport[0].Version);
                    Assert.Contains(source.Graph.Node, n => n.OpType == schema.Name);
                    var envelope = new OnnxEnvelope(false, false, default);
                    var lowered = envelope.Read(source.ToByteArray());
                    Assert.True(envelope.Normalized);
                    Assert.DoesNotContain(lowered.Graph.ValueInfo, v => v.Type?.OptionalType != null || v.Type?.SequenceType != null);
                    var graph = new OnnxGraph(lowered, new Dictionary<string, TensorLayout>(), new(null), default);
                    Assert.All(graph.Nodes, step => Assert.NotNull(step.Semantics));
                    var binding = Assert.IsType<RegionBinding>(RegionBinding.TryBind(graph, 1 << 20, default));
                    var program = binding.Program;
                    Assert.Equal(2, program.InputCount);
                    var emitted = Assert.IsType<ModelProto>(RegionExecutable.Build(graph, binding, default));
                    Assert.Equal("out", emitted.Graph.Output.Single().Name);
                    byte[][] data = [Floats(-3, 5), Floats(2, -7)];
                    Assert.Equal(expected, OnnxRevisionTests.RunOriginal(source, program, data, options));
                    Assert.Equal(expected, Assert.Single(engine.Execute(program, data, default, default).Tensors));
                }
            });
            covered++;
        }
        Assert.Equal(15, covered);
        proof.Complete(nameof(StructuralOperatorTests));
    }

    private static IEnumerable<(ModelProto Model, byte[] Result)> Examples(string op, int since)
    {
        var model = Model(Math.Max(13, since));
        var graph = model.Graph;
        var nodes = graph.Node;
        byte[] first = Floats(-3, 5), second = Floats(2, -7);
        switch (op)
        {
            case "Optional":
            case "OptionalGetElement":
                nodes.Add(Op("Optional", "value", "x"));
                nodes.Add(Op("OptionalGetElement", "out", "value"));
                yield return (model, first);
                if (since < 18) break;
                nodes.Clear();
                nodes.Add(Op("OptionalGetElement", "out", "b"));
                yield return (model, second);
                break;
            case "OptionalHasElement":
                var option = Op("Optional", "value", "x");
                nodes.Add(option);
                nodes.Add(Op("OptionalHasElement", "flag", "value"));
                nodes.Add(Op("Where", "out", "flag", "x", "b"));
                yield return (model, first);
                option.Input.Clear();
                option.Attribute.Add(new AttributeProto { Type = Field.TypeProto, Name = "type", Tp = graph.Input[0].Type });
                yield return (model, second);
                if (since < 18) break;
                nodes.RemoveAt(0);
                nodes[0].Input.Clear();
                yield return (model, second);
                break;
            case "SequenceConstruct":
            case "SequenceAt":
                Index(graph, "last", -1);
                nodes.Add(Op("SequenceConstruct", "seq", "x", "b"));
                nodes.Add(Op("SequenceAt", "out", "seq", "last"));
                yield return (model, second);
                break;
            case "SequenceErase":
                Index(graph, "last", -1);
                nodes.Add(Op("SequenceConstruct", "seq", "x", "b"));
                nodes.Add(Op("SequenceErase", "shorter", "seq"));
                nodes.Add(Op("SequenceAt", "out", "shorter", "last"));
                yield return (model, first);
                break;
            case "SequenceEmpty":
            case "SequenceInsert":
                Index(graph, "start", 0);
                Index(graph, "last", -1);
                nodes.Add(Op("SequenceEmpty", "seq"));
                nodes.Add(Op("SequenceInsert", "one", "seq", "x"));
                nodes.Add(Op("SequenceInsert", "two", "one", "b", "last"));
                nodes.Add(Op("SequenceAt", "out", "two", "start"));
                yield return (model, second);
                break;
            case "SequenceLength":
                graph.Output[0].Type.TensorType.ElemType = 7;
                graph.Output[0].Type.TensorType.Shape.Dim.Clear();
                nodes.Add(Op("SequenceConstruct", "seq", "x", "b", "x"));
                nodes.Add(Op("SequenceLength", "out", "seq"));
                yield return (model, BitConverter.GetBytes(3L));
                break;
            case "ConcatFromSequence":
                var concat = Op(op, "out", "seq");
                concat.Attribute.Add(Int("axis", -1));
                nodes.Add(Op("SequenceConstruct", "seq", "x", "b"));
                nodes.Add(concat);
                graph.Output[0] = FloatPort("out", 4);
                yield return (model, Floats(-3, 5, 2, -7));
                graph.Output[0] = FloatPort("out", 2, 2);
                concat.Attribute.Add(Int("new_axis", 1));
                yield return (model, Floats(-3, 2, 5, -7));
                model.OpsetImport[0].Version = 11;
                yield return (model, Floats(-3, 2, 5, -7));
                break;
            case "SequenceMap":
                Index(graph, "zero", 0);
                nodes.Add(Op("SequenceConstruct", "seq", "x", "b"));
                var map = Op(op, "mapped", "seq", "b");
                map.Attribute.Add(new AttributeProto
                {
                    Name = "body", Type = Field.Graph, G = new GraphProto
                    {
                        Name = "map", Input = { FloatPort("left", 2), FloatPort("right", 2) },
                        Output = { FloatPort("sum", 2) }, Node = { Op("Add", "sum", "left", "right") }
                    }
                });
                nodes.Add(map);
                nodes.Add(Op("SequenceAt", "out", "mapped", "zero"));
                yield return (model, Floats(-1, -2));
                nodes[2] = Op("ConcatFromSequence", "out", "mapped");
                nodes[2].Attribute.Add(Int("axis", 0));
                graph.Output[0] = FloatPort("out", 4);
                yield return (model, Floats(-1, -2, 4, -14));
                break;
            case "SplitToSequence":
                Index(graph, "last", -1);
                nodes.Add(Op(op, "seq", "x"));
                nodes.Add(Op("SequenceAt", "out", "seq", "last"));
                graph.Output[0] = FloatPort("out", 1);
                yield return (model, Floats(5));
                Index(graph, "start", 0);
                nodes[1].Output[0] = "right";
                nodes.Add(Op("SequenceAt", "left", "seq", "start"));
                nodes.Add(Op("Concat", "out", "right", "left"));
                nodes[3].Attribute.Add(Int("axis", 0));
                graph.Output[0] = FloatPort("out", 2);
                yield return (model, Floats(5, -3));
                break;
            default: throw new InvalidDataException(op);
        }
    }
}
