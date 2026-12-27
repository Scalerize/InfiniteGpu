using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public enum AttentionFormat { Explicit, Flat, Microsoft, Cross, PackedQkv, PackedKv }
public enum AttentionMask { Broadcast, PerHead, Logical, Shared }

/// <summary>Build both the submitted layout and a canonical reference from the same
/// logical values. No runtime kernel for packed input is needed by the reference.</summary>
internal sealed record FusedAttentionFixture(AttentionFormat Format, int KeyHeads, AttentionMask Mask,
    bool Cache, bool Scores, int ValueWidth = 4, int History = 2)
{
    internal const int Rows = 5, Heads = 6, Queries = 3, Width = 4;
    internal bool Microsoft => Format is not (AttentionFormat.Explicit or AttentionFormat.Flat);
    internal bool ExpandKeys => KeyHeads != Heads && Mask is AttentionMask.PerHead or AttentionMask.Shared;
    internal bool Packed => Format is AttentionFormat.PackedKv or AttentionFormat.PackedQkv;
    internal bool Lowered => ExpandKeys || Packed || !Microsoft && Cache && History == 0;
    internal int Keys => Format == AttentionFormat.PackedQkv ? Queries : 4;
    internal int Total => (Cache ? History : 0) + Keys;

    internal (byte[] Program, NamedOnnxValue[] Inputs) Build(bool reference = false)
    {
        bool packed = Packed && !reference;
        int keys = reference && ExpandKeys ? Heads : KeyHeads;
        var model = Model("kernel");
        model.OpsetImport[0].Version = Microsoft ? 17 : 23;
        if (Microsoft) model.OpsetImport.Add(new OperatorSetIdProto { Domain = "com.microsoft", Version = 1 });
        var graph = model.Graph;
        var feeds = new List<NamedOnnxValue>();
        var op = Op(Microsoft ? "MultiHeadAttention" : "Attention", [], "context");
        if (Microsoft)
        {
            op.Domain = "com.microsoft";
            Number("num_heads", Heads);
        }
        else
        {
            if (Format == AttentionFormat.Flat)
            {
                Number("q_num_heads", Heads);
                Number("kv_num_heads", keys);
            }
            if (Scores) Number("qk_matmul_output_mode", 3);
        }

        bool explicitHeads = Format == AttentionFormat.Explicit;
        if (packed && Format == AttentionFormat.PackedQkv) Pack(0, "qkv");
        else
        {
            Matrix(0, "q", Queries, Heads, Width, explicitHeads);
            if (packed) Pack(1, "kv");
            else
            {
                bool split = explicitHeads || Format == AttentionFormat.Cross;
                Matrix(1, "k", Keys, keys, Width, split);
                Matrix(2, "v", Keys, keys, ValueWidth, split);
            }
        }
        if (Microsoft)
        {
            if (!Packed && Format != AttentionFormat.Cross)
            {
                const string bias = "bias";
                int length = Heads * (Width * 2 + ValueWidth);
                graph.Initializer.Add(new TensorProto { Name = bias, DataType = 1, Dims = { length },
                    FloatData = { Enumerable.Range(0, length).Select(i => (i % 23 - 13) / 37f) } });
                Bind(3, bias);
            }
            var padding = Enumerable.Range(0, Rows * Total).Select(i => i % 11 == 3 ? 0 : 1).ToArray();
            Add(4, "padding", 6, padding, Total);
        }
        int heads = Mask is AttentionMask.Shared or AttentionMask.PerHead ? Heads : 1;
        int size = heads * Queries * Total;
        int maskSlot = Microsoft ? 5 : 3;
        float Delta(int i) => (i * 13 % 97 - 37) / 71f;
        if (Mask == AttentionMask.Logical)
            Add(maskSlot, "mask", 9, Enumerable.Range(0, Rows * size).Select(i => i % 7 != 3).ToArray(), heads, Queries, Total);
        else if (Mask != AttentionMask.Shared)
            Add(maskSlot, "mask", 1, Enumerable.Range(0, Rows * size).Select(Delta).ToArray(), heads, Queries, Total);
        else
        {
            Bind(maskSlot, "mask");
            int[] dimensions = Microsoft ? [1, heads, Queries, Total] : [heads, Queries, Total];
            graph.Input.Add(Tensor("mask", 1, dimensions.Cast<object>().ToArray()));
            feeds.Add(Input("mask", Enumerable.Range(0, size).Select(Delta).ToArray(), dimensions));
        }

        graph.Output.Add(explicitHeads ? Tensor("context", 1, "batch", Heads, Queries, ValueWidth) :
            Tensor("context", 1, "batch", Queries, Heads * ValueWidth));
        if (Cache)
        {
            int slot = Microsoft ? 6 : 4;
            Matrix(slot, "past_key", History, keys, Width, true);
            Matrix(slot + 1, "past_value", History, keys, ValueWidth, true);
            op.Output.Add("present_key");
            op.Output.Add("present_value");
            graph.Output.Add(Tensor("present_key", 1, "batch", keys, Total, Width));
            graph.Output.Add(Tensor("present_value", 1, "batch", keys, Total, ValueWidth));
        }
        if (Scores)
        {
            while (op.Output.Count < 3) op.Output.Add("");
            op.Output.Add("scores");
            graph.Output.Add(Tensor("scores", 1, "batch", Heads, Queries, Total));
        }
        graph.Node.Add(op);
        return (model.ToByteArray(), feeds.ToArray());

        void Number(string name, int value) => op.Attribute.Add(new AttributeProto
            { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = value });

        void Bind(int slot, string name)
        {
            while (op.Input.Count <= slot) op.Input.Add("");
            op.Input[slot] = name;
        }

        void Add<T>(int slot, string name, int type, T[] values, params int[] shape)
        {
            Bind(slot, name);
            graph.Input.Add(Tensor(name, type, ["batch", .. shape.Cast<object>()]));
            feeds.Add(Input(name, values, [Rows, .. shape]));
        }

        static float Element(int slot, int row, int head, int token, int feature) =>
            MathF.Sin(.053f * (113 * slot + 47 * row + 31 * head + 11 * token + 7 * feature));

        void Matrix(int slot, string name, int length, int count, int width, bool rankFour)
        {
            var values = new float[Rows * count * length * width];
            for (int b = 0; b < Rows; b++)
            for (int h = 0; h < count; h++)
            for (int t = 0; t < length; t++)
            for (int d = 0; d < width; d++)
            {
                int coord = rankFour ? h * length + t : t * count + h;
                int original = slot == 0 ? h : h * KeyHeads / count;
                values[(b * count * length + coord) * width + d] = Element(slot, b, original, t, d);
            }
            Add(slot, name, 1, values, rankFour ? [count, length, width] : [length, count * width]);
        }

        void Pack(int start, string name)
        {
            int count = 3 - start, index = 0;
            var values = new float[Rows * Keys * Heads * count * Width];
            for (int b = 0; b < Rows; b++)
            for (int t = 0; t < Keys; t++)
            for (int h = 0; h < Heads; h++)
            for (int slot = start; slot < 3; slot++)
            for (int d = 0; d < Width; d++) values[index++] = Element(slot, b, h, t, d);
            Add(start, name, 1, values, Keys, Heads, count, Width);
        }
    }
}
