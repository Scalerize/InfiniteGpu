using Google.FlatBuffers;
using InfiniteGPU.Compute.Operators;
using System.Runtime.InteropServices;

namespace InfiniteGPU.Runtime.LiteRT;

// BuiltinOptions is a union discriminator distinct from the operator code. Only tables emitted here
// are listed. The numerical tags are part of the TFL3 format and cannot be inferred from declaration order.
internal enum LiteOptions : byte
{
    None = 0, Conv2D = 1, DepthwiseConv2D = 2, Pool2D = 5, FullyConnected = 8, Softmax = 9, Concat = 10,
    Add = 11, ResizeBilinear = 15, Reshape = 17, SpaceToDepth = 19, Mul = 21, Pad = 22, Transpose = 26,
    Reducer = 27, Sub = 28, Div = 29, Exp = 33, LogSoftmax = 36, Cast = 37, MaximumMinimum = 39,
    Less = 41, Neg = 42, PadV2 = 43, Greater = 44, GreaterEqual = 45, LessEqual = 46, Tile = 51,
    Equal = 53, NotEqual = 54, Pow = 56, LogicalOr = 60, LogicalAnd = 62, LogicalNot = 63, Square = 66,
    ResizeNearestNeighbor = 74, LeakyRelu = 75, MirrorPad = 77, Abs = 78, AddN = 82, Cos = 84,
    HardSwish = 91, DepthToSpace = 94, SelectV2 = 98, BatchMatMul = 101, Cumsum = 102,
    BroadcastTo = 104, Gelu = 116, Sign = 123
}

internal readonly record struct LiteBuiltin(int Code, LiteOptions Options = LiteOptions.None, int Version = 1, bool Flag = false,
    bool Right = false, float Scalar = 0, int Axis = 0, int[]? Shape = null, Convolution? Window = null,
    Pooling? Pool = null);

/// <summary>Write the supported tables of TensorFlow Lite schema v3 (2.20).
/// Table fields use schema ordinals. All vectors are little-endian, including on ARM64.</summary>
internal sealed class LiteWriter
{
    private readonly FlatBufferBuilder _builder = new(2048);
    private readonly List<int> _values = [], _buffers = [], _operators = [], _codes = [];
    private readonly Dictionary<(int Code, int Version), int> _indices = [];

    private readonly int _portCount;
    private long _remaining;

    internal LiteWriter(int portCount, long tensorBytes)
    {
        _portCount = portCount;
        _remaining = Math.Min(8L << 20, LiteModel.MaxTensorBytes - tensorBytes);
        Reserve(0);
        _builder.StartTable(3);
        _buffers.Add(_builder.EndTable()); // Every nonconstant references this empty sentinel.
    }

    // Reserve all converter-owned tensors before allocating buffers, including parameters
    // and layout permutations. Logical IR values are already in TensorRegion.TensorBytes.
    internal void Reserve(long bytes)
    {
        if (bytes < 0 || bytes > _remaining)
            throw new NotSupportedException("LiteRT scratch space exceeds the regional workspace limit.");
        _remaining -= bytes;
    }

    internal int Value(TensorSpec spec)
    {
        if (_values.Count >= _portCount) Reserve(spec.Bytes);
        Span<int> shape = stackalloc int[spec.Dimensions.Length];
        for (int i = 0; i < shape.Length; ++i) shape[i] = checked((int)spec.Dimensions[i]);
        Tensor(spec.Type == ScalarType.Float32 ? (sbyte)0 : (sbyte)6, shape, 0);
        return _values.Count - 1;
    }

    private void Tensor(sbyte type, ReadOnlySpan<int> dimensions, int buffer)
    {
        int shape = Vector(dimensions);
        var name = _builder.CreateString(FormattableString.Invariant($"v{_values.Count:D4}"));
        _builder.StartTable(10);
        _builder.AddOffset(0, shape, 0);
        _builder.AddSbyte(1, type, 0);
        _builder.AddUint(2, (uint)buffer, 0);
        _builder.AddOffset(3, name.Value, 0);
        _builder.AddBool(8, true, false); // has_rank distinguishes scalar [] from an unknown rank.
        _values.Add(_builder.EndTable());
    }

    internal int Scalar(float value) => Constant([BitConverter.SingleToInt32Bits(value)], type: 0, scalar: true);
    internal int Index(int value) => Constant([value], scalar: true);
    internal int Padding(ReadOnlySpan<int> pairs) => Constant(pairs, pairs: true);

    internal int ZeroBias(int channels)
    {
        if ((long)channels * sizeof(float) > _remaining)
            throw new NotSupportedException("The generated bias exceeds the regional workspace limit.");
        return Constant(new int[channels], type: 0);
    }

    private int Constant(ReadOnlySpan<int> values, sbyte type = 2, bool scalar = false, bool pairs = false)
    {
        Reserve((long)values.Length * sizeof(int));
        // Buffer.data is a byte vector with force_align:16, not a vector of offsets.
        _builder.StartVector(1, checked(values.Length * sizeof(int)), 16);
        for (int i = values.Length - 1; i >= 0; --i) _builder.AddInt(values[i]);
        int data = _builder.EndVector().Value;
        _builder.StartTable(3);
        _builder.AddOffset(0, data, 0);
        _buffers.Add(_builder.EndTable());
        Tensor(type, scalar ? [] : pairs ? [values.Length / 2, 2] : [values.Length], _buffers.Count - 1);
        return _values.Count - 1;
    }

    internal void Operator(LiteBuiltin op, ReadOnlySpan<int> inputs, int output, int[]? parameters)
    {
        if (!_indices.TryGetValue((op.Code, op.Version), out int index))
        {
            index = _codes.Count;
            _indices.Add((op.Code, op.Version), index);
            _builder.StartTable(4);
            _builder.AddSbyte(0, (sbyte)Math.Min(127, op.Code), 0);
            _builder.AddInt(2, op.Version, 1);
            _builder.AddInt(3, op.Code, 0);
            _codes.Add(_builder.EndTable());
        }
        int args = parameters == null ? Vector(inputs) : Vector([.. inputs, Constant(parameters)]);
        int results = Vector([output]);
        int options = Options(op);
        _builder.StartTable(14);
        _builder.AddUint(0, (uint)index, 0);
        _builder.AddOffset(1, args, 0);
        _builder.AddOffset(2, results, 0);
        _builder.AddByte(3, (byte)op.Options, 0);
        _builder.AddOffset(4, options, 0);
        _operators.Add(_builder.EndTable());
    }

    private int Options(LiteBuiltin op)
    {
        if (op.Options == LiteOptions.None) return 0;
        int shape = op.Shape == null ? 0 : Vector(op.Shape);
        _builder.StartTable(op.Options switch
        {
            LiteOptions.Conv2D or LiteOptions.DepthwiseConv2D => 7,
            LiteOptions.Pool2D => 6,
            LiteOptions.ResizeBilinear => 4,
            _ => 3
        });
        switch (op.Options)
        {
            case LiteOptions.Conv2D or LiteOptions.DepthwiseConv2D:
                // The depth multiplier precedes activation and dilation in DepthwiseConv2DOptions.
                var axes = op.Window!.Axes;
                bool depthwise = op.Options == LiteOptions.DepthwiseConv2D;
                Geometry(op.Flag, axes[^1].Stride, axes.Length == 1 ? 1 : axes[0].Stride);
                if (depthwise) _builder.AddInt(3, op.Axis, 0);
                _builder.AddInt(depthwise ? 5 : 4, checked((int)axes[^1].Dilation), 1);
                _builder.AddInt(depthwise ? 6 : 5, axes.Length == 1 ? 1 : checked((int)axes[0].Dilation), 1);
                break;
            case LiteOptions.Pool2D:
                var pool = op.Pool!.Axes;
                Geometry(op.Flag, pool[^1].Stride, pool.Length == 1 ? 1 : pool[0].Stride);
                _builder.AddInt(3, checked((int)pool[^1].Kernel), 0);
                _builder.AddInt(4, pool.Length == 1 ? 1 : checked((int)pool[0].Kernel), 0);
                break;
            case LiteOptions.SpaceToDepth or LiteOptions.DepthToSpace:
                _builder.AddInt(0, op.Axis, 0);
                break;
            case LiteOptions.ResizeBilinear:
                // The first two fields are deprecated. Size is a separate INT32 input.
                _builder.AddBool(2, op.Flag, false);
                _builder.AddBool(3, op.Right, false);
                break;
            case LiteOptions.Cast:
                // The only emitted cast is BOOL (6) to FLOAT32 (0).
                _builder.AddSbyte(0, 6, 0);
                _builder.AddSbyte(1, 0, 0);
                break;
            case LiteOptions.Softmax or LiteOptions.LeakyRelu:
                _builder.AddFloat(0, op.Scalar, 0);
                break;
            case LiteOptions.Concat:
                _builder.AddInt(0, op.Axis, 0);
                break;
            case LiteOptions.Reshape:
                _builder.AddOffset(0, shape, 0);
                break;
            case LiteOptions.Reducer or LiteOptions.Gelu:
                _builder.AddBool(0, op.Flag, false);
                break;
            case LiteOptions.BatchMatMul or LiteOptions.Cumsum:
                _builder.AddBool(0, op.Flag, false);
                _builder.AddBool(1, op.Right, false);
                break;
        }
        return _builder.EndTable();
    }

    private void Geometry(bool same, long width, long height)
    {
        _builder.AddSbyte(0, same ? (sbyte)0 : (sbyte)1, 0); // SAME or VALID
        _builder.AddInt(1, checked((int)width), 0);
        _builder.AddInt(2, checked((int)height), 0);
    }

    internal byte[] Finish(int inputCount, ReadOnlySpan<int> outputs)
    {
        int[] inputs = [.. Enumerable.Range(0, inputCount)];
        int graphName = _builder.CreateString("main").Value;
        int tensors = Tables(_values), args = Vector(inputs), results = Vector(outputs), operators = Tables(_operators);
        _builder.StartTable(6);
        _builder.AddOffset(0, tensors, 0);
        _builder.AddOffset(1, args, 0);
        _builder.AddOffset(2, results, 0);
        _builder.AddOffset(3, operators, 0);
        _builder.AddOffset(4, graphName, 0);
        int subgraphs = Vector([_builder.EndTable()], offsets: true);

        int inputMap = Ports("input", inputs), outputMap = Ports("output", outputs);
        int key = _builder.CreateString("serving_default").Value;
        _builder.StartTable(5);
        _builder.AddOffset(0, inputMap, 0);
        _builder.AddOffset(1, outputMap, 0);
        _builder.AddOffset(2, key, 0);
        int signatures = Vector([_builder.EndTable()], offsets: true);
        int codes = Tables(_codes), buffers = Tables(_buffers);
        _builder.StartTable(8);
        _builder.AddUint(0, 3, 0);
        _builder.AddOffset(1, codes, 0);
        _builder.AddOffset(2, subgraphs, 0);
        _builder.AddOffset(4, buffers, 0);
        _builder.AddOffset(7, signatures, 0);
        _builder.Finish(_builder.EndTable(), "TFL3");
        return _builder.SizedByteArray();
    }

    private int Ports(string prefix, ReadOnlySpan<int> ports)
    {
        var maps = new int[ports.Length];
        for (int i = 0; i < ports.Length; ++i)
        {
            // Pad to preserve numeric order in consumers sorting signature keys.
            int name = _builder.CreateString(FormattableString.Invariant($"{prefix}{i:D4}")).Value;
            _builder.StartTable(2);
            _builder.AddOffset(0, name, 0);
            _builder.AddUint(1, (uint)ports[i], 0);
            maps[i] = _builder.EndTable();
        }
        return Vector(maps, offsets: true);
    }

    private int Tables(List<int> tables) => Vector(CollectionsMarshal.AsSpan(tables), offsets: true);

    private int Vector(ReadOnlySpan<int> values, bool offsets = false)
    {
        _builder.StartVector(sizeof(int), values.Length, sizeof(int));
        for (int i = values.Length - 1; i >= 0; --i)
            if (offsets) _builder.AddOffset(values[i]);
            else _builder.AddInt(values[i]);
        return _builder.EndVector().Value;
    }
}
