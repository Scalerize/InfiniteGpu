using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Partitioning;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class FusedRowTests
{
    // Five samples force 1/2/2. Several unrelated channel dimensions are
    // also five, so a positional split alone would corrupt shared parameters.
    private const int Rows = 5;
    private const string MicrosoftDomain = "com.microsoft";

    private sealed class Sample(string name, int version = 17)
    {
        private readonly ModelProto _model = Model(name);
        private readonly List<NamedOnnxValue> _inputs = [];
        private readonly HashSet<string> _batched = [];

        internal string Feed<T>(string port, T[] data, int[] shape, bool batch = false)
        {
            if (batch) _batched.Add(port);
            _inputs.Add(Input(port, data, shape));
            return port;
        }

        private static int Count(int[] shape) => shape.Aggregate(1, (size, width) => size * width);

        internal string Numbers(string port, int[] shape, bool batch = false) => Feed(port,
            Enumerable.Range(0, Count(shape)).Select(i => ((i * 37 + port.Length * 11) % 101 - 50) / 48f).ToArray(),
            shape, batch);

        internal string Vectors(string name, params int[] tail) => Numbers(name, [Rows, .. tail], true);

        internal string Bytes(string name, int[] shape) => Feed(name,
            Enumerable.Range(0, Count(shape)).Select(i => (byte)(116 + i * 31 % 25)).ToArray(), shape);

        internal string Run(string operation, string[] inputs, string output, bool microsoft = false,
            params AttributeProto[] attributes)
        {
            var node = Op(operation, inputs, output);
            if (microsoft)
            {
                if (_model.OpsetImport.Count == 1)
                    _model.OpsetImport.Add(new OperatorSetIdProto { Domain = MicrosoftDomain, Version = 1 });
                node.Domain = MicrosoftDomain;
            }
            if (operation == "EmbedLayerNormalization") node.Output.Add("mask_index");
            node.Attribute.Add(attributes);
            _model.Graph.Node.Add(node);
            return output;
        }

        internal void ExposeSum() => _model.Graph.Node[^1].Output.Add(["", "", "residual"]);

        internal SharedInputFixture Finish(string source, params int[] tail)
        {
            _model.OpsetImport[0].Version = version;
            var graph = _model.Graph;
            foreach (var (name, value) in TensorLayout.ReadInputs(_inputs))
            {
                var dimensions = value.Dimensions.Cast<object>().ToArray();
                if (_batched.Contains(name)) dimensions[0] = "batch";
                graph.Input.Add(Tensor(name, value.ElementType, dimensions));
            }
            Run("Tanh", [source], "y");
            graph.Output.Add(Tensor("y", 1, ["batch", .. tail.Cast<object>()]));
            if (graph.Node.Any(n => n.OpType == "EmbedLayerNormalization"))
                graph.Output.Add(Tensor("mask_index", 6, "batch"));
            return new(_model, _inputs.ToArray());
        }
    }

    private static AttributeProto Int(string name, long value) =>
        new() { Name = name, I = value, Type = AttributeProto.Types.AttributeType.Int };
    private static AttributeProto Text(string name, string value) =>
        new() { Name = name, S = ByteString.CopyFromUtf8(value), Type = AttributeProto.Types.AttributeType.String };

    private static SharedInputFixture Floating(string name)
    {
        int version = name switch { "RMSNormalization" => 23, "Group18" => 18, "Group21" => 21, _ => 17 };
        var g = new Sample(name, version);
        switch (name)
        {
            case "FusedMatMul" or "Transposed":
            {
                bool flip = name == "Transposed";
                return g.Finish(g.Run("FusedMatMul", [g.Vectors("x", 3, 16),
                    g.Numbers("w", flip ? [5, 16] : [16, 5])], "z", true, Int("transB", flip ? 1 : 0)), 3, 5);
            }
            case "FusedGemm":
                return g.Finish(g.Run(name, [g.Vectors("x", 16), g.Numbers("w", [16, 5]),
                    g.Numbers("b", [5])], "z", true, Text("activation", "Relu")), 5);
            case "FusedConv":
                return g.Finish(g.Run(name, [g.Vectors("x", 4, 5, 5), g.Numbers("w", [5, 4, 3, 3]),
                    g.Numbers("b", [5])], "z", true, Text("activation", "Relu")), 5, 3, 3);
            case "Group18" or "Group21":
                int channels = version == 18 ? 2 : 8;
                return g.Finish(g.Run("GroupNormalization", [g.Vectors("x", 8, 2, 3),
                    g.Numbers("scale", [channels]), g.Numbers("bias", [channels])], "z", false, Int("num_groups", 2)), 8, 2, 3);
            case "RMSNormalization":
                return g.Finish(g.Run(name, [g.Vectors("x", 3, 16), g.Numbers("scale", [16])], "z"), 3, 16);
            case "SkipLayerNormalization" or "SkipSimplifiedLayerNormalization":
                return g.Finish(g.Run(name, [g.Vectors("x", 3, 16), g.Vectors("skip", 3, 16),
                    g.Numbers("scale", [16]), g.Numbers("bias", [16])], "z", true), 3, 16);
            case "SkipSum" or "SkipSimplifiedSum":
                var norm = name == "SkipSum" ? "SkipLayerNormalization" : "SkipSimplifiedLayerNormalization";
                var output = g.Run(norm, [g.Vectors("x", 3, 16), g.Vectors("skip", 3, 16),
                    g.Numbers("scale", [16]), g.Numbers("bias", [16])], "normalized", true);
                g.ExposeSum();
                return g.Finish(g.Run("Add", [output, "residual"], "z"), 3, 16);
            case "EmbedLayerNormalization" or "Positions":
                string Index(string id, Func<int, int> fn) =>
                    g.Feed(id, Enumerable.Range(0, Rows * 3).Select(fn).ToArray(), [Rows, 3], true);
                var inputs = new List<string>
                {
                    Index("ids", i => i % 9), Index("segments", i => i % 2),
                    g.Numbers("words", [9, 16]), g.Numbers("positions", [3, 16]), g.Numbers("types", [2, 16]),
                    g.Numbers("scale", [16]), g.Numbers("bias", [16]), Index("mask", i => i % 5 == 0 ? 0 : 1)
                };
                if (name == "Positions") inputs.Add(Index("indices", i => (2 * i + i / 3) % 3));
                return g.Finish(g.Run("EmbedLayerNormalization", inputs.ToArray(), "z", true), 3, 16);
            default:
                var x = g.Vectors("x", 3, 16);
                return g.Finish(g.Run(name, name == "Gelu" ? [x] : [x, g.Numbers("b", [16])], "z", true), 3, 16);
        }
    }
}
