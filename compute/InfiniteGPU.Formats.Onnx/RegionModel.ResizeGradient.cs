using System.Runtime.InteropServices;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Formats.Onnx;

public static partial class RegionModel
{
    private static void LowerSampling(GraphProto graph, NodeProto node, ResizeOperation forward,
        ResizeAdjoint? op, CancellationToken cancellation)
    {
        string value = node.Input[0];
        node.Input.Clear();
        if (op is { Nearest: true })
        {
            // Both nearest modes duplicate the same input cells for integral
            // scales. Sum the repeated blocks without a spatial index map.
            var shape = new long[2 + 2 * op.SpatialRank];
            var axes = new long[op.SpatialRank];
            shape[0] = op.InputShape[0];
            shape[1] = op.InputShape[1];
            for (int i = 0; i < op.SpatialRank; ++i)
            {
                shape[2 + 2 * i] = op.InputShape[2 + i];
                shape[3 + 2 * i] = op.Factors[i];
                axes[i] = 3 + 2 * i;
            }
            node.OpType = "ReduceSum";
            node.Input.Add(Emit("Reshape", [value, Vector(shape)]));
            node.Input.Add(Vector(axes));
            node.Attribute.Add(Integer("keepdims", 0));
            return;
        }

        var image = forward as FilteredResize;
        if (op == null && image == null) throw new InvalidDataException("A forward filter is required.");
        long From(int axis) => op?.OutputShape[axis] ?? image!.Source[axis];
        long To(int axis) => op?.InputShape[axis] ?? image!.Parameters[axis - 2];
        int first = 2;
        while (first < forward.Rank && From(first) == To(first)) ++first;
        if (first == forward.Rank)
        {
            node.OpType = "Identity";
            node.Input.Add(value);
            return;
        }

        // Build one compact forward or transposed interpolation stencil per resized
        // spatial axis. The weight table is shared across batches and channels.
        for (int axis = forward.Rank - 1; axis >= first; --axis)
        {
            if (From(axis) == To(axis)) continue;
            cancellation.ThrowIfCancellationRequested();
            int count = (int)To(axis), width = op?.Width(axis) ?? image!.Taps(axis, false);
            int cells = checked(count * width);
            var positions = new long[cells];
            var weights = new float[cells];
            var active = new byte[cells];
            if (image != null) image.Fill(axis, op != null, positions, weights, active, cancellation);
            else
            {
                var cursors = new int[count];
                int scale = op!.Factors[axis - 2];
                for (int j = 0; j < op.OutputShape[axis]; ++j)
                {
                    if ((j & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    double center = forward.Sampling == ResizeSampling.LinearAligned
                        ? (double)j / scale : (j + .5) / scale - .5;
                    center = Math.Clamp(center, 0, count - 1);
                    int left = (int)center;
                    float fraction = (float)(center - left);
                    Append(left, j, 1f - fraction);
                    if (fraction != 0f) Append(left + 1, j, fraction);
                }

                void Append(int source, int destination, float coefficient)
                {
                    if (cursors[source] >= width) throw new InvalidDataException("Invalid interpolation stencil.");
                    int cell = source * width + cursors[source]++;
                    positions[cell] = destination;
                    weights[cell] = coefficient;
                    active[cell] = 1;
                }
            }
            long[] shape = [count, width, .. Enumerable.Repeat(1L, forward.Rank - 1 - axis)];
            string indices = Parameter(ScalarType.Int64, [count, width], MemoryMarshal.AsBytes(positions.AsSpan()));
            string factors = Parameter(ScalarType.Float32, shape, MemoryMarshal.AsBytes(weights.AsSpan()));
            string valid = Parameter(ScalarType.Bool, shape, active);
            string zero = Parameter(ScalarType.Float32, [], new byte[sizeof(float)]);
            string taps = Emit("Gather", [value, indices], Integer("axis", axis));
            string products = Emit("Mul", [taps, factors]);
            // Unused entries of a stencil must not leak a NaN from position zero.
            string used = Emit("Where", [valid, products, zero]);
            string reduction = Vector([axis + 1]);
            if (axis == first)
            {
                node.OpType = "ReduceSum";
                node.Input.AddRange([used, reduction]);
                node.Attribute.Add(Integer("keepdims", 0));
            }
            else value = Emit("ReduceSum", [used, reduction], Integer("keepdims", 0));
        }

        string Vector(long[] values) =>
            Parameter(ScalarType.Int64, [values.Length], MemoryMarshal.AsBytes(values.AsSpan()));

        string Parameter(ScalarType type, long[] shape, ReadOnlySpan<byte> bytes)
        {
            string id = $"{node.Name}_tap_{graph.Initializer.Count}";
            ByteString data;
            if (BitConverter.IsLittleEndian || type == ScalarType.Bool) data = ByteString.CopyFrom(bytes);
            else
            {
                var canonical = bytes.ToArray();
                int width = type == ScalarType.Int64 ? sizeof(long) : sizeof(float);
                for (int i = 0; i < canonical.Length; i += width) canonical.AsSpan(i, width).Reverse();
                data = ByteString.CopyFrom(canonical);
            }
            graph.Initializer.Add(new TensorProto
            {
                Name = id, DataType = (int)type, Dims = { shape }, RawData = data
            });
            return id;
        }

        string Emit(string operation, string[] arguments, params AttributeProto[] attributes)
        {
            string id = $"{node.Name}_interpolation_{graph.Node.Count}";
            graph.Node.Add(new NodeProto
            {
                Name = id, OpType = operation, Input = { arguments }, Output = { id }, Attribute = { attributes }
            });
            return id;
        }
    }
}
