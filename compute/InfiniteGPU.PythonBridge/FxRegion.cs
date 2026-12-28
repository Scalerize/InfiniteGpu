using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Stable codes on the version 1 FX pipe. Append new codes, never renumber.</summary>
public enum FxOp
{
    Sum = 0, Greater = 1, Multiply = 2, Sin = 3, Square = 4, Mean = 5,
    Abs = 6, Acos = 7, Acosh = 8, Asin = 9, Asinh = 10, Atan = 11, Atanh = 12, Ceil = 13,
    Cos = 14, Cosh = 15, Erf = 16, Exp = 17, Floor = 18, Log = 19, Neg = 20, Reciprocal = 21,
    Relu = 22, Round = 23, Sigmoid = 24, Sign = 25, Sinh = 26, Sqrt = 27, Tan = 28, Tanh = 29,
    LogicalNot = 30, IsNaN = 31, Add = 32, Subtract = 33, Divide = 34, Power = 35, Maximum = 36,
    Minimum = 37, Equal = 38, GreaterOrEqual = 39, Less = 40, LessOrEqual = 41, LogicalAnd = 42,
    LogicalOr = 43, LogicalXor = 44, MatMul = 45, Max = 46, Min = 47, Product = 48, Transpose2D = 49,
    Softmax = 50, LogSoftmax = 51, SumAxis = 52, MeanAxis = 53, SumAxisKeep = 54, Aten = 55
}
public enum FxElementType
{
    Float32, Bool, Int64, Int32, Complex64, Int8, UInt8, QInt8, QUInt8, Float64, UInt64,
    Float16, BFloat16, Float8E4M3FN, Int16
}

/// <summary>Dense, row-major CPU payload. Scalars have shape [].</summary>
public sealed record FxTensor(FxElementType Type, int[] Shape, byte[] Data)
{
    public const int MaximumBytes = 32 << 20;
    public int? ChannelAxis { get; init; }
    // Reconstructed from the checked operation in the interpreter, never read
    // from a caller or from the wire. The serialized payload remains row-major.
    internal bool CoordinateRows { get; init; }
    internal bool SequenceMajor { get; init; }

    public static FxElementType ResultType(TensorSpec spec) => spec.IsAffineQuantized ?
        spec.Type == ScalarType.Int8 ? FxElementType.QInt8 : FxElementType.QUInt8 : ResultType(spec.Type);

    public static FxElementType ResultType(ScalarType type) => type switch
    {
        ScalarType.Float32 => FxElementType.Float32,
        ScalarType.Float64 => FxElementType.Float64,
        ScalarType.Float16 => FxElementType.Float16,
        ScalarType.BFloat16 => FxElementType.BFloat16,
        ScalarType.Float8E4M3FN => FxElementType.Float8E4M3FN,
        ScalarType.Int16 => FxElementType.Int16,
        ScalarType.Bool => FxElementType.Bool,
        ScalarType.Int64 => FxElementType.Int64,
        ScalarType.UInt64 => FxElementType.UInt64,
        ScalarType.Int32 => FxElementType.Int32,
        ScalarType.Complex64 => FxElementType.Complex64,
        ScalarType.Int8 => FxElementType.Int8,
        ScalarType.UInt8 => FxElementType.UInt8,
        _ => throw new InvalidDataException("Unsupported FX result type.")
    };

    public static int ByteCount(FxElementType type, ReadOnlySpan<int> shape, int? channelAxis = null)
    {
        int size = type switch
        {
            FxElementType.Float32 => sizeof(float),
            FxElementType.Float64 => sizeof(double),
            FxElementType.Float16 or FxElementType.BFloat16 or FxElementType.Int16 => sizeof(ushort),
            FxElementType.Float8E4M3FN => 1,
            FxElementType.Bool => 1,
            FxElementType.Int64 or FxElementType.UInt64 => sizeof(long),
            FxElementType.Int32 => sizeof(int),
            FxElementType.Complex64 => 2 * sizeof(float),
            FxElementType.Int8 or FxElementType.UInt8 or FxElementType.QInt8 or FxElementType.QUInt8 => 1,
            _ => throw new InvalidDataException("Unsupported FX element type.")
        };
        if (shape.Length > 8 || channelAxis is int index &&
            (type is not (FxElementType.QInt8 or FxElementType.QUInt8) || (uint)index >= (uint)shape.Length))
            throw new InvalidDataException("Invalid FX tensor rank or channel axis.");
        foreach (int axis in shape)
        {
            if (axis < 1 || axis > MaximumBytes / size)
                throw new InvalidDataException("Invalid FX tensor dimensions.");
            size *= axis;
        }
        if (type is FxElementType.QInt8 or FxElementType.QUInt8)
        {
            int count = channelAxis is int channel ? shape[channel] : 1;
            if (count > (MaximumBytes - size) / AffineParameters.PrefixBytes)
                throw new InvalidDataException("Affine parameters exceed the FX tensor limit.");
            size += count * AffineParameters.PrefixBytes;
        }
        return size;
    }

    internal TensorSpec Specification()
    {
        Validate();
        return Specification(Type, Shape, ChannelAxis);
    }

    internal static TensorSpec Specification(FxElementType type, int[] shape, int? channelAxis = null) =>
        new(type switch
        {
            FxElementType.Float32 => ScalarType.Float32,
            FxElementType.Float64 => ScalarType.Float64,
            FxElementType.Float16 => ScalarType.Float16,
            FxElementType.BFloat16 => ScalarType.BFloat16,
            FxElementType.Float8E4M3FN => ScalarType.Float8E4M3FN,
            FxElementType.Int16 => ScalarType.Int16,
            FxElementType.Bool => ScalarType.Bool,
            FxElementType.Int64 => ScalarType.Int64,
            FxElementType.UInt64 => ScalarType.UInt64,
            FxElementType.Int32 => ScalarType.Int32,
            FxElementType.Complex64 => ScalarType.Complex64,
            FxElementType.Int8 or FxElementType.QInt8 => ScalarType.Int8,
            FxElementType.UInt8 or FxElementType.QUInt8 => ScalarType.UInt8,
            _ => throw new InvalidDataException("Invalid FX dtype.")
        }, Array.ConvertAll(shape, static i => (long)i), type is FxElementType.QInt8 or FxElementType.QUInt8, channelAxis);

    public static int ResultByteCount(FxElementType type, ReadOnlySpan<int> shape, int? channelAxis = null)
    {
        int zero = shape.IndexOf(0);
        if (zero < 0) return ByteCount(type, shape, channelAxis);
        if (shape.Length > 8 || channelAxis.HasValue || type is not
            (FxElementType.Int64 or FxElementType.Float32 or FxElementType.Bool))
            throw new InvalidDataException("Invalid empty FX result.");
        // All other axes still have to describe a legal bounded tensor.
        Span<int> nonempty = stackalloc int[shape.Length];
        shape.CopyTo(nonempty);
        nonempty[zero] = 1;
        _ = ByteCount(type, nonempty);
        return 0;
    }

    public void Validate() => Check(false);
    public void ValidateResult() => Check(true);

    private void Check(bool output)
    {
        if (Shape == null || Data == null || Data.Length != (output
                ? ResultByteCount(Type, Shape, ChannelAxis)
                : ByteCount(Type, Shape, ChannelAxis)) ||
            Type == FxElementType.Bool && Data.AsSpan().ContainsAnyExcept((byte)0, (byte)1))
            throw new InvalidDataException("Invalid FX tensor payload.");
        if (Type is FxElementType.QInt8 or FxElementType.QUInt8)
            AffineParameters.Validate(Data, ChannelAxis is int axis ? Shape[axis] : 1, Type == FxElementType.QInt8);
    }
}

/// <summary>Only a versioned identity crosses the worker boundary. The receiver owns its schema.</summary>
public sealed record FxMapIdentity(string Name, string Overload, string Revision);

/// <summary>Exact source overload and operand slots. Binding must prove any write is private to the graph.</summary>
public sealed record FxAtenCall(string Name, string Overload, int[] Slots, AtenArguments Arguments)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FxMapIdentity? Map { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Output { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Parts { get; init; }

    [JsonIgnore]
    public LibrarySchema? MapSource
    {
        get => Map == null ? null :
            Map.Revision == LibrarySchemas.Standard.TorchVersion &&
            AtenOperations.Resolve(Map.Name, Map.Overload) is { } schema ? schema :
            throw new InvalidDataException("Unknown ATen tensor-list source.");
        init
        {
            if (value != null && !ReferenceEquals(value, AtenOperations.Resolve(value.Name, value.Overload)))
                throw new InvalidDataException("Unregistered ATen tensor-list source.");
            Map = value == null ? null : new(value.Name, value.Overload, LibrarySchemas.Standard.TorchVersion);
        }
    }

    public LibrarySchema Resolve()
    {
        var source = AtenOperations.Resolve(Name, Overload);
        if (source == null || source.Overload != Overload || AtenOperations.Kind(source) == null ||
            AtenOperations.IsMap(source) ||
            MapSource is { } map && !AtenOperations.IsMapElement(map, source))
            throw new InvalidDataException("Unknown ATen signature.");
        return source;
    }

    internal void Validate(int input, int next)
    {
        var schema = Resolve();
        if (Slots == null || Slots.Length > 64 || Arguments == null ||
            (Slots.Length == 0 ? input != -1 || schema.Inputs.Length != 0 : Slots[0] != input ||
                schema.Inputs.Length == 0 && !AtenOperations.IsAnyDequantize(schema)) ||
            Slots.Any(i => (uint)i >= next))
            throw new InvalidDataException("Invalid ATen operands.");
        if (MapSource is { } mapped && AtenOperations.HasScaleVector(mapped)
            ? Parts is < 1 or > AtenOperations.MaximumMapLength || (uint)Output >= Parts ||
                Slots.Length != schema.Inputs.Length + 1 || Arguments.Values is not []
            : AtenOperations.ForwardLayer(Name) != null
            ? Parts != 0 || (uint)Output >= RecurrentAdjoint.Ports || Slots.Length != AtenOperations.LayerOperands(schema)
            : AtenOperations.IsScaling(schema)
            ? Parts != 0 || (uint)Output >= AtenOperations.ScalePorts(schema, Slots.Length)
            : AtenOperations.IsOptimizer(schema)
            ? Parts != 0 || (uint)Output >= AtenOperations.OptimizerPorts(schema) ||
                Slots.Length != AtenOperations.OptimizerOperands(schema)
            : AtenOperations.IsAffineList(schema)
            ? Parts is < 1 or > 64 || (uint)Output >= Parts ||
                Slots.Length != Parts + Math.Max(0, schema.Inputs.Length - 1)
            : AtenOperations.IsPrivateStorage(schema)
            ? Parts != 0 || Output != 0 || Slots.Length != (schema.Inputs[^1].Out ? 3 : 2)
            : AtenOperations.IsScanHelper(schema)
            ? Parts != 0 || (uint)Output >= 2 || Slots.Length != 3
            : AtenOperations.IsHistogramGrid(schema)
            ? Parts is < 1 or > 9 || (uint)Output >= Parts || schema.WritesState && Slots.Length != 2
            : AtenOperations.IsGradientList(schema)
            ? Parts != AtenOperations.GradientListLength(schema, Arguments, Slots.Length) || (uint)Output >= Parts
            : AtenOperations.IsListView(schema)
            ? Parts != AtenOperations.ViewCount(schema, Slots.Length) || (uint)Output >= Parts
            : AtenOperations.IsCoordinateTuple(schema)
            ? Parts is < 1 or > 32 || (uint)Output >= Parts || Slots.Length != 1
            : AtenOperations.IsPartition(schema)
            ? Parts is < 1 or > Runtime.TensorRegion.MaximumOutputs || (uint)Output >= Parts || Slots.Length != schema.Inputs.Length
            : Parts != 0 || (uint)Output >= schema.Outputs.Length)
            throw new InvalidDataException("Invalid ATen output index.");
        Arguments.Validate(schema);
    }
}

public sealed record FxStep(FxOp Op, int Input, int? Other = null, float? Scalar = null, FxAtenCall? Call = null)
{
    internal static FxStep MapElement(AtenTensorMap map, int lane)
    {
        var element = map.Items[lane];
        bool vector = AtenOperations.HasScaleVector(map.Source);
        return new(FxOp.Aten, element.Slots[0],
            Call: new(map.Element.Name, map.Element.Overload, element.Slots, element.Arguments)
            {
                MapSource = map.Source, Output = vector ? lane : 0, Parts = vector ? map.Items.Length : 0
            });
    }

    internal bool IsAxis => Op is FxOp.Softmax or FxOp.LogSoftmax or FxOp.SumAxis or FxOp.MeanAxis or FxOp.SumAxisKeep;

    internal FxStep[] PartitionResults(int count)
    {
        if (Call is not { Map: null, Output: 0, Parts: 0 } call || count is < 1 or > Runtime.TensorRegion.MaximumOutputs)
            throw new InvalidDataException("Invalid partition arity.");
        var schema = call.Resolve();
        if (AtenOperations.IsAffineList(schema)
            ? count != AtenOperations.AffineListLength(schema, call.Slots.Length)
            : AtenOperations.IsHistogramGrid(schema)
            ? count > 9 || schema.WritesState && call.Slots.Length != count + 1
            : AtenOperations.IsGradientList(schema)
            ? count != AtenOperations.GradientListLength(schema, call.Arguments, call.Slots.Length)
            : AtenOperations.IsListView(schema)
            ? count != AtenOperations.ViewCount(schema, call.Slots.Length)
            : AtenOperations.IsCoordinateTuple(schema)
            ? count > 32 || call.Slots.Length != 1
            : !AtenOperations.IsPartition(schema) || call.Slots.Length != (schema.WritesState ? count + 1 : schema.Inputs.Length))
            throw new InvalidDataException("Invalid partition operands.");
        var result = new FxStep[count];
        for (int port = 0; port < count; ++port)
        {
            int[] slots = !schema.WritesState ? call.Slots : AtenOperations.IsAffineList(schema)
                ? [.. call.Slots.AsSpan(0, call.Slots.Length - count), call.Slots[call.Slots.Length - count + port]]
                : [call.Slots[0], call.Slots[port + 1]];
            result[port] = this with { Call = call with { Slots = slots, Output = port, Parts = count } };
        }
        return result;
    }

    // Both compiled and eager dispatch must expose the same tuple in schema
    // order. Each slot still refers to the same source operation and operands.
    internal FxStep[]? TupleResults()
    {
        if (Call is not { } call) return null;
        int count = call.Name == AtenOperations.WeightQuantization || AtenOperations.IsScanHelper(call.Resolve()) ? 2 : call.Resolve().Outputs.Length;
        if (count is not (2 or 3 or 4) &&
            !(count == 5 && call.Name is "_sparse_semi_structured_tile" or "_native_batch_norm_legit_functional" or "_thnn_fused_gru_cell_backward" or
                "_thnn_fused_lstm_cell_backward" or "_thnn_differentiable_gru_cell_backward" or
                "_thnn_differentiable_lstm_cell_backward") &&
            !(count == 6 && call.Name == "_fused_moving_avg_obs_fq_helper_functional") &&
            !(count is 5 or 6 && (AtenOperations.IsBatchWrapper(call.Resolve()) ||
                AtenOperations.IsLayerWrapper(call.Name)))) return null;
        var result = new FxStep[count];
        for (int port = 0; port < result.Length; ++port)
            result[port] = this with { Call = call with { Output = port } };
        return result;
    }

    public void Validate(int next)
    {
        if (Op == FxOp.Aten && Call != null && Other == null && Scalar == null)
        {
            Call.Validate(Input, next);
            return;
        }
        if (Op == FxOp.Aten || Call != null) throw new InvalidDataException("Unexpected ATen call metadata.");
        bool valid = Op switch
        {
            FxOp.Greater or FxOp.Multiply or FxOp.Add or FxOp.Subtract or FxOp.Divide or FxOp.Power or
                FxOp.Equal or FxOp.GreaterOrEqual or FxOp.Less or FxOp.LessOrEqual =>
                Other.HasValue != Scalar.HasValue,
            FxOp.MatMul or FxOp.Minimum or FxOp.Maximum or FxOp.LogicalAnd or FxOp.LogicalOr or FxOp.LogicalXor =>
                Other.HasValue && !Scalar.HasValue,
            _ when IsAxis => !Other.HasValue && Scalar is >= -8 and <= 7 && MathF.Truncate(Scalar.Value) == Scalar,
            _ => Enum.IsDefined(Op) && !Other.HasValue && !Scalar.HasValue
        };
        if (!valid || (uint)Input >= next || Other is int other && (uint)other >= next ||
            Scalar is float scalar && !float.IsFinite(scalar))
            throw new InvalidDataException("Invalid FX operation or operand.");
    }
}

/// <summary>Slots 0..InputCount-1 hold runtime inputs. Step i produces slot InputCount+i.</summary>
public sealed record FxRegion(int Id, int InputCount, IReadOnlyList<FxStep> Steps, IReadOnlyList<int> Outputs)
{
    // A tensor factory may start an FX plan without external tensor operands. Binding
    // provides the scalar literal. The executable region still has a physical input.
    public static bool ValidSize(int inputs, int steps, int outputs) =>
        Runtime.TensorRegion.ValidSize(inputs == 0 ? 1 : inputs, steps, outputs);

    // Keep the sign bit clear on the pipe. A plan number and the execution sequence are
    // independent. Replaying a plan or compiling more plans never changes its phase.
    private const int BackwardBit = 1 << 30;

    internal int BackwardId() => (uint)Id < BackwardBit ? Id | BackwardBit :
        throw new InvalidDataException("Expected a forward FX plan.");

    public RegionPhase ResolvePhase(bool training)
    {
        if (Id < 0) throw new InvalidDataException("Invalid FX region ID.");
        if ((Id & BackwardBit) == 0) return training ? RegionPhase.Forward : RegionPhase.Inference;
        if (!training) throw new InvalidDataException("An inference task cannot execute a backward FX region.");
        return RegionPhase.Backward;
    }
}

/// <summary>Invoked synchronously with real tensors only, outside the interpreter lock.</summary>
public interface IFxExecutor
{
    IReadOnlyList<FxTensor> Execute(FxRegion region, IReadOnlyList<FxTensor> inputs, CancellationToken ct);
}
