using Microsoft.ML.OnnxRuntime;
using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public enum QkvLayout { Separate, Split, Index, TransposeThenIndex }

internal sealed record AttentionFixture(ModelProto Program, NamedOnnxValue[] Inputs)
{
    internal const int Rows = 5, Heads = 5, Tokens = 7, Size = 3, Width = Heads * Size;

    private static float[] Values(int size, int seed) => Enumerable.Range(0, size)
        .Select(index => ((index * seed + 3 * (index / 29)) % 127 - 63) / 128f).ToArray();

    // Deliberately use the same integer for the number of examples and the number of heads.
    // The rank-three positional bias is shared, but its leading axis still needs a head cut.
    internal static AttentionFixture Create(QkvLayout layout, bool dynamicBias = false,
        int sourceTokens = Tokens, int kvHeads = Heads)
    {
        var program = Model("independent");
        var graph = program.Graph;
        var inputs = new List<NamedOnnxValue>();
        graph.Input.Add(Tensor("offset", 1, Heads, 1, sourceTokens));
        inputs.Add(Input("offset", Values(Heads * sourceTokens, 13), Heads, 1, sourceTokens));
        graph.Input.Add(Tensor("valid", 1, "batch", 1, Tokens, sourceTokens));
        var mask = new float[Rows * Tokens * sourceTokens];
        for (int i = 0; i < mask.Length; i++)
            if (i % sourceTokens > i / sourceTokens % Tokens) mask[i] = -10000;
        inputs.Add(Input("valid", mask, Rows, 1, Tokens, sourceTokens));

        if (layout != QkvLayout.Separate)
        {
            Feed("x", 11, Tokens, Width);
            Float("w", 19, Width * 3, Width);
            if (dynamicBias) Feed("b", 23, Tokens, Width * 3);
            else Float("b", 23, Width * 3);
            graph.Node.Add(Op("Transpose", ["w"], "columns"));
            graph.Node.Add(Op("MatMul", ["x", "columns"], "linear"));
            graph.Node.Add(Op("Add", ["b", "linear"], "packed"));
            if (layout == QkvLayout.Split)
            {
                var split = Op("Split", ["packed"], "a", "b1", "c");
                split.Attribute.Add(Int("axis", -1));
                graph.Node.Add(split);
                graph.Initializer.Add(new TensorProto { Name = "dims", DataType = 7, Dims = { 4 },
                    Int64Data = { 0, 0, Heads, Size } });
                foreach (string part in new[] { "a", "b1", "c" })
                    graph.Node.Add(Op("Reshape", [part, "dims"], part + "4"));
            }
            else
            {
                graph.Initializer.Add(new TensorProto { Name = "dims", DataType = 7, Dims = { 5 },
                    Int64Data = { 0, 0, 3, Heads, Size } });
                graph.Node.Add(Op("Reshape", ["packed", "dims"], "grouped"));
                bool transposed = layout == QkvLayout.TransposeThenIndex;
                if (transposed) Permute("grouped", "blocks", 2, 0, 3, 1, 4);
                // Deliberately store K before Q and use both kinds of index.
                Select(1, transposed ? "query" : "a4");
                Select(0, "b14");
                Select(-1, transposed ? "value" : "c4");
            }
            if (layout == QkvLayout.TransposeThenIndex) Permute("b14", "key", 0, 1, 3, 2);
            else
            {
                Permute("a4", "query", 0, 2, 1, 3);
                Permute("b14", "key", 0, 2, 3, 1);
                Permute("c4", "value", 0, 2, 1, 3);
            }
        }
        else
        {
            Feed("query", 3, Heads, Tokens, Size);
            Feed("key", 5, kvHeads, Size, sourceTokens);
            Feed("value", 7, kvHeads, sourceTokens, Size);
        }
        var scale = Op("Constant", [], "scale");
        scale.Attribute.Add(new AttributeProto { Name = "value", Type = AttributeProto.Types.AttributeType.Tensor,
            T = new TensorProto { DataType = 1, FloatData = { .625f } } });
        graph.Node.Add(scale);
        graph.Node.Add(Op("MatMul", ["query", "key"], "scores"));
        graph.Node.Add(Op("Mul", ["scores", "scale"], "scaled"));
        graph.Node.Add(Op("Add", ["offset", "scaled"], "position"));
        graph.Node.Add(Op("Add", ["position", "valid"], "masked"));
        var softmax = Op("Softmax", ["masked"], "probabilities");
        softmax.Attribute.Add(Int("axis", -1));
        graph.Node.Add(softmax);
        graph.Node.Add(Op("Identity", ["probabilities"], "normalized"));
        graph.Node.Add(Op("MatMul", ["normalized", "value"], "context"));
        graph.Output.Add(Tensor("context", 1, "batch", Heads, Tokens, Size));
        return new(program, inputs.ToArray());

        void Feed(string name, int seed, params int[] shape)
        {
            graph.Input.Add(Tensor(name, 1, ["batch", .. shape.Cast<object>()]));
            inputs.Add(Input(name, Values(shape.Aggregate(Rows, (a, b) => a * b), seed), [Rows, .. shape]));
        }

        void Float(string name, int seed, params long[] shape) => graph.Initializer.Add(new TensorProto
        {
            Name = name, DataType = 1, Dims = { shape },
            FloatData = { Values((int)shape.Aggregate(1L, (a, b) => a * b), seed) }
        });

        void Select(int index, string output)
        {
            bool transposed = layout == QkvLayout.TransposeThenIndex;
            string key = output + "_index";
            graph.Initializer.Add(new TensorProto { Name = key, DataType = 7, Int64Data = { index } });
            var gather = Op("Gather", [transposed ? "blocks" : "grouped", key], output);
            gather.Attribute.Add(Int("axis", transposed ? 0 : -3));
            graph.Node.Add(gather);
        }

        void Permute(string name, string output, params long[] order)
        {
            var transpose = Op("Transpose", [name], output);
            transpose.Attribute.Add(new AttributeProto { Name = "perm", Type = AttributeProto.Types.AttributeType.Ints,
                Ints = { order } });
            graph.Node.Add(transpose);
        }

        static AttributeProto Int(string name, int value) =>
            new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value };
    }
}
