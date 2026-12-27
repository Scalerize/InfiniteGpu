using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

internal sealed record QuantizedFixture(ModelProto Model, NamedOnnxValue[] Inputs)
{
    internal static QuantizedFixture Create(bool image, int groups, int channels, bool vector, bool live, int? k = null)
    {
        int depth = k ?? (image ? 3 : 17);
        var model = Graphs.Model("channels");
        var graph = model.Graph;
        string[] ports = ["x", "xscale", "xzero", "weight", "scales", "zeros", "yscale", "yzero"];
        var node = Op(image ? "QLinearConv" : "QLinearMatMul", ports, "y");
        if (image)
        {
            node.Attribute.Add(new AttributeProto { Name = "group", Type = AttributeProto.Types.AttributeType.Int, I = groups });
            if (vector) node.Input.Add("bias");
        }
        graph.Node.Add(node);
        int[] features = image ? [depth * groups, 5, 6] : [3, depth];
        int[] filters = image ? [channels, depth, 3, 2] : [depth, channels];
        graph.Input.Add(Tensor("x", 2, ["batch", .. features.Cast<object>()]));
        graph.Output.Add(Tensor("y", 2, image ? ["batch", channels, 3, 5] : ["batch", 3, channels]));
        static int Count(int[] shape) => shape.Aggregate(1, (size, width) => size * width);
        static byte[] Bytes(int n, int prime) => Enumerable.Range(0, n).Select(i => (byte)(113 + i * prime % 31)).ToArray();
        List<NamedOnnxValue> inputs = [Input("x", Bytes(5 * Count(features), 17), [5, .. features])];

        void Add<T>(string name, int type, T[] data, int[] shape, bool shared = false) where T : unmanaged
        {
            if (live && shared)
            {
                graph.Input.Add(Tensor(name, type, shape.Cast<object>().ToArray()));
                inputs.Add(Input(name, data, shape));
                return;
            }
            graph.Initializer.Add(new TensorProto
            {
                Name = name, DataType = type, Dims = { shape.Select(n => (long)n) },
                RawData = ByteString.CopyFrom(System.Runtime.InteropServices.MemoryMarshal.AsBytes(data.AsSpan()))
            });
        }
        Add("xscale", 1, new[] { .0625f }, []);
        Add("xzero", 2, new byte[] { 128 }, []);
        Add("weight", 2, Bytes(Count(filters), 11), filters);
        int[] factors = vector ? [channels] : [1];
        Add("scales", 1, Enumerable.Range(0, factors[0]).Select(i => (i % 7 + 1) / 64f).ToArray(), factors, vector);
        Add("zeros", 2, Enumerable.Repeat((byte)128, factors[0]).ToArray(), factors, vector);
        Add("yscale", 1, new[] { .0625f }, []);
        Add("yzero", 2, new byte[] { 128 }, []);
        if (image && vector) Add("bias", 6, Enumerable.Range(0, channels).Select(i => 8 * i - 16).ToArray(), [channels], true);
        return new(model, inputs.ToArray());
    }

    internal static QuantizedFixture Signed(bool image, bool signedInput, bool signedWeights, bool signedOutput, int groups = 1)
    {
        var sample = Create(image, groups, groups == 1 ? 5 : 2 * groups, true, false);
        var graph = sample.Model.Graph;
        void Convert(string name)
        {
            var tensor = graph.Initializer.Single(item => item.Name == name);
            tensor.DataType = 3;
            tensor.RawData = ByteString.CopyFrom(tensor.RawData.Select(v => (byte)(v ^ 0x80)).ToArray());
        }
        if (signedInput)
        {
            var source = sample.Inputs[0].AsTensor<byte>();
            sample.Inputs[0] = Input("x", source.Select(v => (sbyte)(v - 128)).ToArray(), source.Dimensions.ToArray());
            graph.Input[0].Type.TensorType.ElemType = 3;
            Convert("xzero");
        }
        if (signedWeights)
        {
            Convert("weight");
            Convert("zeros");
        }
        if (signedOutput)
        {
            graph.Output[0].Type.TensorType.ElemType = 3;
            Convert("yzero");
        }
        return sample;
    }

    internal static QuantizedFixture Integer(int groups, bool signedInput, bool signedWeights,
        bool centerInput = true, bool centerWeights = true)
    {
        var sample = Signed(true, signedInput, signedWeights, false, groups);
        var graph = sample.Model.Graph;
        var op = graph.Node.Single();
        op.OpType = "ConvInteger";
        op.Input.Clear();
        op.Input.Add(["x", "weight"]);
        if (centerInput || centerWeights) op.Input.Add(centerInput ? "xzero" : "");
        if (centerWeights)
        {
            op.Input.Add("zeros");
            var center = graph.Initializer.Single(t => t.Name == "zeros");
            center.RawData = ByteString.CopyFrom(new[] { center.RawData[0] });
            center.Dims.Clear();
        }
        foreach (var item in graph.Initializer.Where(t => !op.Input.Contains(t.Name)).ToArray())
            graph.Initializer.Remove(item);
        graph.Output[0].Type.TensorType.ElemType = 6;
        return sample;
    }

    internal static QuantizedFixture Matrix(string layout)
    {
        int banks = layout == "coincident" ? 5 : layout.StartsWith("batch", StringComparison.Ordinal) ? 2 : 1;
        var sample = Create(false, 1, 5, layout.EndsWith("scale", StringComparison.Ordinal), false);
        var graph = sample.Model.Graph;
        if (layout == "vector")
        {
            graph.Input[0] = Tensor("x", 2, 17);
            graph.Output[0] = Tensor("y", 2, 5);
            sample.Inputs[0] = Input("x", sample.Inputs[0].AsTensor<byte>().Take(17).ToArray(), 17);
        }
        if (banks > 1)
        {
            var weights = graph.Initializer.Single(t => t.Name == "weight");
            var bytes = weights.RawData;
            weights.RawData = ByteString.CopyFrom(Enumerable.Range(0, banks).SelectMany(i =>
                i % 2 == 0 ? bytes.AsEnumerable() : bytes.Reverse()).ToArray());
            weights.Dims.Insert(0, banks);
            if (layout != "coincident")
            {
                var x = sample.Inputs[0].AsTensor<byte>();
                sample.Inputs[0] = Input("x", x.Concat(x.Reverse()).ToArray(), 5, banks, 3, 17);
                graph.Input[0] = Tensor("x", 2, "batch", banks, 3, 17);
                graph.Output[0] = Tensor("y", 2, "batch", banks, 3, 5);
            }
        }
        foreach (string key in new[] { "scales", "zeros" })
        {
            var item = graph.Initializer.Single(t => t.Name == key);
            if (layout == "column-scale") item.Dims.Insert(0, 1);
            if (layout == "batch-scale")
            {
                item.RawData = ByteString.CopyFrom(item.RawData.Concat(item.RawData).ToArray());
                item.Dims.Insert(0, 1);
                item.Dims.Insert(0, banks);
            }
        }
        return sample;
    }
}
