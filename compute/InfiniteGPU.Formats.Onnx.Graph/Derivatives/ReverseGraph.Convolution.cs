using InfiniteGPU.Compute.Operators;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Training;

internal abstract partial class ReverseGraph
{
    // Spatial dimensions must be known, but the leading batch can remain symbolic.
    protected readonly Dictionary<string, long[]> _spatial = new(StringComparer.Ordinal);
    private readonly Dictionary<NodeProto, Window> _windows = new(ReferenceEqualityComparer.Instance);

    private sealed record Window(Convolution Op, long[] Input, long[] Filter, long[] Pads,
        long[] Strides, long[] Dilation, long[] OutputPadding);

    private void TrackSpatialShape(NodeProto node)
    {
        if (!_spatial.TryGetValue(node.Input[0], out var input)) return;
        if (node.OpType is "Identity" or "Relu" or "LeakyRelu" or "Tanh" or "Sigmoid" or "Softplus" or
            "Elu" or "Mish" or "Gelu" or
            "Softsign" or "Neg" or "Abs" or "Exp" or "Log" or "Softmax" or "LogSoftmax")
        {
            _spatial[node.Output[0]] = input;
            return;
        }
        if (node.OpType != "Conv" || node.Input.Count is not (2 or 3) ||
            !_fixed.TryGetValue(node.Input[1], out var filter) ||
            OnnxOperations.Normalize(node, _opset, input.Length) is not Convolution conv) return;
        var output = conv.OutputShape(input, filter);
        int rank = conv.Axes.Length;
        var pads = new long[rank * 2];
        var strides = new long[rank];
        var dilation = new long[rank];
        var remainder = new long[rank];
        checked
        {
            for (int i = 0; i < rank; i++)
            {
                var axis = conv.Axes[i];
                strides[i] = axis.Stride;
                dilation[i] = axis.Dilation;
                long last = (output[i + 2] - 1) * axis.Stride + (filter[i + 2] - 1) * axis.Dilation + 1;
                if (conv.Padding is PaddingMode.SameLower or PaddingMode.SameUpper)
                {
                    long extra = Math.Max(0, last - input[i + 2]);
                    pads[i] = conv.Padding == PaddingMode.SameLower ? (extra + 1) / 2 : extra / 2;
                    pads[rank + i] = extra - pads[i];
                }
                else
                {
                    pads[i] = axis.Before;
                    pads[rank + i] = axis.After;
                }
                remainder[i] = input[i + 2] + pads[i] + pads[i + rank] - last;
                if (remainder[i] < 0 || remainder[i] >= axis.Stride) throw Invalid();
            }
        }
        _spatial[node.Output[0]] = output;
        _windows[node] = new(conv, input, filter, pads, strides, dilation, remainder);
    }

    private void ConvolutionBackward(NodeProto node, string dy, Action<int, string, bool> send)
    {
        if (!_windows.TryGetValue(node, out var window)) throw Unsupported();
        string x = node.Input[0], weight = node.Input[1];
        long groups = window.Op.Groups;
        int rank = window.Op.Axes.Length;
        long[] spatial = Enumerable.Range(2, rank).Select(axis => (long)axis).ToArray();
        if (_active.Contains(x))
        {
            string dx = Emit("ConvTranspose", [dy, weight], Int("group", groups), Ints("pads", window.Pads),
                Ints("strides", window.Strides), Ints("dilations", window.Dilation),
                Ints("output_padding", window.OutputPadding));
            send(0, dx, false);
        }
        if (_active.Contains(weight))
        {
            // Sum over examples by exchanging batch and channel. For G groups, first move the
            // group axis next to the batch. One grouped convolution covers every filter.
            string data;
            if (groups == 1) data = Emit("Transpose", [x], Ints("perm", [1, 0, .. spatial]));
            else
            {
                long width = window.Filter[1];
                var dimensions = window.Input[2..];
                string blocks = Reshape(x, Integers([-1, groups, width, .. dimensions]));
                var axes = spatial.Select(axis => axis + 1).ToArray();
                string byGroup = Emit("Transpose", [blocks], Ints("perm", [2, 1, 0, .. axes]));
                data = Reshape(byGroup, Integers([width, -1, .. dimensions]));
            }
            string upstream = Emit("Transpose", [dy], Ints("perm", [1, 0, .. spatial]));
            string dw = Emit("Conv", [data, upstream], Int("group", groups), Ints("pads", window.Pads),
                Ints("strides", window.Dilation), Ints("dilations", window.Strides));
            // An incomplete stride can emit additional taps outside the original filter.
            if (window.OutputPadding.Where((r, i) => r >= window.Dilation[i]).Any())
                dw = Emit("Slice", dw, Integers(new long[rank]), Integers(window.Filter[2..]), Integers(spatial));
            send(1, Emit("Transpose", [dw], Ints("perm", [1, 0, .. spatial])), false);
        }
        if (node.Input.Count == 3 && _active.Contains(node.Input[2]))
            send(2, Emit("ReduceSum", [dy, Integers([0, .. spatial])], Int("keepdims", 0)), false);
    }
}
