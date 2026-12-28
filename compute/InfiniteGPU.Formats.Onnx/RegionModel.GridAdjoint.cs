using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    // Standard opset-18 tensor operations. Flatten the spatial axes, retain
    // batches and keep channels contiguous for each GatherND and ScatterElements.
    private static void LowerGridAdjoint(GraphProto graph, NodeProto node, GridAdjoint operation, TensorSpec[] inputs)
    {
        var nodes = new List<NodeProto>();
        var e = new OnnxExpression(node.Domain, new RegionNames(node.Name), nodes);
        string destination = node.Output[0];
        long n = inputs[0].Dimensions[0];
        var zero = Number(0);
        var one = Number(1);
        string last = e.Vector(2);
        if (operation.Affine is AffineGrid transform) Affine(transform);
        else Sample(operation.Sampler!);
        graph.Node.AddRange(nodes);

        void Affine(AffineGrid transform)
        {
            long[] shape = [.. transform.Size.AsSpan()[2..]];
            long points = shape.Aggregate(1L, (p, length) => p * length);
            int d = shape.Length;
            string[] columns = new string[d + 1];
            string column = e.Vector(points, 1);
            for (int i = 0; i < d; ++i)
            {
                int axis = d - i - 1;
                long size = shape[axis];
                string values = zero;
                if (size > 1)
                {
                    string indices = e.Call("Range", [zero, Number(size), one]);
                    // Align true: (2i - (s-1))/(s-1). Align false: (2i - (s-1))/s.
                    string position = Sub(Add(indices, indices), Number(size - 1));
                    string normalized = e.Call("Div", [position, Number(transform.AlignCorners ? size - 1 : size)]);
                    long[] dims = [.. Enumerable.Repeat(1L,d)];
                    dims[axis] = size;
                    values = e.Call("Reshape", [normalized, e.Vector(dims)]);
                }
                columns[i] = e.Call("Reshape", [e.Call("Expand", [values, e.Vector(shape)]), column]);
            }
            columns[d] = e.Call("Expand", [one, column]);
            string basis = e.Call("Concat", columns, Integer("axis", 1));
            string gradient = e.Call("Reshape", [node.Input[0], e.Vector(n, points, d)]);
            e.Assign(destination, "MatMul", [Swap(gradient), basis]);
        }

        void Sample(GridSampling sampler)
        {
            int d = sampler.Rank - 2;
            long channels = inputs[1].Dimensions[1];
            long pixels = inputs[1].Bytes / sizeof(float) / n / channels;
            long points = inputs[0].Bytes / sizeof(float) / n / channels;
            bool nearest = sampler.Interpolation == GridInterpolation.Nearest;
            bool border = sampler.Padding == GridPadding.Border;
            if (operation.Coordinates && nearest)
            {
                e.Assign(destination, "ConstantOfShape", [e.Vector([.. inputs[2].Dimensions])]);
                return;
            }
            string seed = Swap(e.Call("Reshape", [node.Input[0], e.Vector(n, channels, points)]));
            string coordinates = e.Call("Reshape", [node.Input[2], e.Vector(n, points, d)]);
            string source = operation.Coordinates
                ? Swap(e.Call("Reshape", [node.Input[1], e.Vector(n, channels, pixels)]))
                : e.Call("ConstantOfShape", [e.Vector(n, pixels, channels)]);
            string[] rates = new string[d];
            string?[] sums = new string?[d];
            var taps = new (string Position, string Weight, string Inside)[d,2];
            long stride = 1;
            string half = Number(.5f);
            for (int axis = 0; axis < d; ++axis)
            {
                long size = inputs[1].Dimensions[^(axis + 1)];
                string high = Number(size - 1);
                string u = e.Call("Gather", [coordinates, e.Vector(axis)], Integer("axis", 2));
                string scale = Number(sampler.AlignCorners ? size - 1 : size);
                string twice = Mul(Add(Clip(u, Number(-8), Number(8)), one), scale);
                string raw = Mul(sampler.AlignCorners ? twice : Sub(twice, one), half);
                string x = border ? Clip(raw, zero, high) : raw;
                string floor = e.Call(nearest ? "Round" : "Floor", [x]);
                string fraction = Sub(x, floor);
                string rate = Mul(scale, half);
                if (border)
                    rate = e.Call("Where", [And(e.Call("Greater", [raw,zero]), e.Call("Less", [raw,high])), rate, zero]);
                rates[axis] = rate;
                for (int side = 0; side < (nearest ? 1 : 2); ++side)
                {
                    string v = side == 0 ? floor : Add(floor, one);
                    string valid = And(e.Call("GreaterOrEqual", [v,zero]), e.Call("LessOrEqual", [v,high]));
                    string index = e.Cast(Clip(v, zero, high), (int)ScalarType.Int64);
                    if (stride != 1) index = Mul(index, e.Long(stride));
                    taps[axis,side] = (index, nearest ? one : side == 0 ? Sub(one,fraction) : fraction, valid);
                }
                stride *= size;
            }
            string expanded = e.Vector(n, points, channels);
            for (int tap = 0; tap < sampler.Taps; ++tap)
            {
                var (index,weight,valid) = taps[0,tap & 1];
                for (int j = 1; j < d; ++j)
                {
                    var next = taps[j,tap >> j & 1];
                    index = Add(index, next.Position);
                    valid = And(valid, next.Inside);
                    weight = Mul(weight, next.Weight);
                }
                if (!operation.Coordinates)
                {
                    string updates = e.Call("Where", [valid, Mul(seed, weight), zero]);
                    source = e.Call("ScatterElements", [source, e.Call("Expand", [index,expanded]), updates],
                        Integer("axis",1), Label("reduction","add"));
                    continue;
                }
                string picked = e.Call("GatherND", [source,index], Integer("batch_dims",1));
                string dot = e.Call("ReduceSum", [Mul(picked,seed),last], Integer("keepdims",1));
                string value = e.Call("Where", [valid,dot,zero]);
                for (int axis = 0; axis < d; ++axis)
                {
                    string term = value;
                    for (int j = 0; j < d; ++j)
                        if (j != axis) term = Mul(term, taps[j,tap >> j & 1].Weight);
                    string previous = sums[axis] ?? zero;
                    sums[axis] = (tap >> axis & 1) == 1 ? Add(previous,term) : Sub(previous,term);
                }
            }
            if (operation.Coordinates)
            {
                string[] columns = [.. Enumerable.Range(0,d).Select(i => Mul(sums[i]!, rates[i]))];
                string flat = e.Call("Concat", columns, Integer("axis",2));
                e.Assign(destination, "Reshape", [flat,e.Vector([.. inputs[2].Dimensions])]);
            }
            else e.Assign(destination, "Reshape", [Swap(source),e.Vector([.. inputs[1].Dimensions])]);
        }

        string Swap(string x) => e.Call("Transpose", [x], Vector("perm", [0,2,1]));
        string Add(string x, string y) => e.Call("Add", [x,y]);
        string Mul(string x, string y) => e.Call("Mul", [x,y]);
        string Sub(string x, string y) => e.Call("Sub", [x,y]);
        string And(string x, string y) => e.Call("And", [x,y]);
        string Clip(string x, string low, string high) => e.Call("Clip", [x,low,high]);
        string Number(float value) => e.Constant(new TensorProto { DataType = (int)ScalarType.Float32, FloatData = { value } });
    }
}
