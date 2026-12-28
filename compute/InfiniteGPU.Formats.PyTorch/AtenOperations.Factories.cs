using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Calls without tensor operands are bound to an immutable scalar. No dummy model input is
    // requested from the sender, and a standalone region never needs to upload an unrelated tensor.
    private static AtenBinding Construct(LibrarySchema schema, AtenArguments arguments)
    {
        arguments.Validate(schema);
        if (arguments.Flag("requires_grad") || arguments.Flag("pin_memory") ||
            arguments.Get("names") is not (null or AtenNone) || arguments.Get("device") is not (null or AtenNone) ||
            arguments.Get("layout") is not (null or AtenNone)) throw Unsupported();

        var dtype = (arguments.Get("dtype") as AtenType)?.Value;
        if (schema.Name is "tensor" or "as_tensor" && schema.Overload == "complex")
        {
            if (dtype != null || arguments.Get("t") is not AtenComplex pair) throw Unsupported();
            var join = new MatrixRoutine(MatrixFunction.JoinComplex);
            return new(join, [0, 1],
                [new(ScalarType.Float32, BitConverter.GetBytes((float)pair.Real)),
                 new(ScalarType.Float32, BitConverter.GetBytes((float)pair.Imaginary))],
                RegionShapes.Infer(join, [new(ScalarType.Float32, []), new(ScalarType.Float32, [])]));
        }
        PortableOperation operation;
        if (schema.Name is "linspace" or "logspace")
            return BindSampledAxis(schema, [], arguments);
        if (schema.Name is "triu_indices" or "tril_indices")
            operation = TriangularCoordinates(schema.Name == "triu_indices", arguments, dtype);
        else if (schema.Name is "fft_fftfreq" or "fft_rfftfreq")
            operation = FrequencyBins(schema.Name == "fft_rfftfreq", arguments, dtype);
        else if (schema.Name is "hann_window" or "hamming_window" or "blackman_window" or "bartlett_window" or "kaiser_window")
            operation = BindSignalWindow(schema, arguments, dtype);
        else if (schema.Name is "_list_to_tensor" or "arange" or "range" ||
            schema.Name is "tensor" or "as_tensor" && schema.Overload is "" or "list")
            operation = Series(schema, arguments, dtype);
        else if (schema.Name == "eye")
        {
            long rows = arguments.Integer("n");
            long columns = arguments.Integer("m", rows);
            if (rows is < 1 or > int.MaxValue || columns is < 1 or > int.MaxValue) throw Invalid();
            operation = new IdentityMatrix((int)rows, (int)columns, dtype ?? ScalarType.Float32);
        }
        else
        {
            var value = schema.Name switch
            {
                "ones" => new AtenInteger("fill_value", 1),
                "zeros" or "_efficientzerotensor" => new AtenInteger("fill_value", 0),
                "full" => arguments.Get("fill_value"),
                "tensor" or "as_tensor" => arguments.Get("t"),
                "scalar_tensor" => arguments.Get("s"),
                _ => throw Unsupported()
            };
            var inferred = schema.Name is "ones" or "zeros" or "_efficientzerotensor" or "scalar_tensor" ? ScalarType.Float32 :
                value is AtenFlag ? ScalarType.Bool : value is AtenInteger && schema.Overload != "float"
                    ? ScalarType.Int64 : ScalarType.Float32;
            operation = Filled(arguments.Axes("size"), dtype ?? inferred, value);
        }

        return new(operation, [0], [new(ScalarType.Float32, new byte[sizeof(float)])],
            RegionShapes.Infer(operation, [new(ScalarType.Float32, [])]));
    }

    private static AtenBinding Construct(LibrarySchema schema, OperationKind kind, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments)
    {
        // The second operand of *_as determines a static shape, not tensor data.
        var source = inputs[0];
        PortableOperation operation = kind switch
        {
            OperationKind.Shape => new TensorExtent(kind),
            OperationKind.AxisRange => new AxisRange(arguments.Integer("dim")),
            OperationKind.OneHot => arguments.Integer("num_classes", -1) switch
            {
                > 0 and <= int.MaxValue and var depth => new CategoryIndicator(depth),
                -1 => throw Unsupported(), // Needs a reduction over live label data before allocating.
                _ => throw Invalid()
            },
            OperationKind.ConstantOfShape => NewTensor(schema.Name, source.Type, arguments),
            OperationKind.Reshape or OperationKind.Expand when inputs.Count == 2 =>
                new ShapeTransform(kind, inputs[1].Dimensions.AsSpan()),
            _ => throw Invalid()
        };
        var result = RegionShapes.Infer(operation, [source]);
        if (inputs.Count == 2 && !result.Dimensions.AsSpan().SequenceEqual(inputs[1].Dimensions.AsSpan())) throw Invalid();
        return new(operation, [0], [], result);
    }

    private static SignalWindow BindSignalWindow(LibrarySchema schema, AtenArguments arguments, ScalarType? type)
    {
        if (type is not (null or ScalarType.Float32)) throw Unsupported();
        long length = arguments.Integer("window_length");
        if (length is < 1 or > 16777216) throw Unsupported();
        int n = (int)length;
        bool periodic = arguments.Get("periodic") is not AtenFlag { Value: false };
        return schema.Name switch
        {
            "hann_window" => new(OperationKind.HannWindow, n, periodic),
            "blackman_window" => new(OperationKind.BlackmanWindow, n, periodic),
            "bartlett_window" => new(OperationKind.BartlettWindow, n, periodic),
            "hamming_window" => new(OperationKind.HammingWindow, n, periodic,
                Coefficient("alpha", .54f), Coefficient("beta", .46f)),
            "kaiser_window" => new(OperationKind.KaiserWindow, n, periodic, beta: Coefficient("beta", 12)),
            _ => throw Unsupported()
        };

        float Coefficient(string name, float fallback) =>
            arguments.Get(name) is { } value ? FloatLiteral(value) : fallback;
    }

    private static PortableOperation Series(LibrarySchema schema, AtenArguments arguments, ScalarType? type)
    {
        if (schema.Name is "_list_to_tensor" or "tensor" or "as_tensor")
        {
            var key = schema.Name == "_list_to_tensor" ? "self" : "data";
            if (arguments.Get(key) is not AtenIntegers { Values.Length: > 0 } list) throw Unsupported();
            long[] shape = [list.Values.Length];
            if (schema.Name == "_list_to_tensor")
            {
                if (list.Values.Any(n => n is < int.MinValue or > int.MaxValue)) throw Unsupported();
                return TensorLiteral.Signed32(shape, list.Values);
            }
            return type switch
            {
                null or ScalarType.Int64 => TensorLiteral.Integers(shape, list.Values),
                ScalarType.Float32 => TensorLiteral.Floats(shape, [.. list.Values.Select(i => (float)i)]),
                ScalarType.Bool => new TensorLiteral(ScalarType.Bool, shape, [.. list.Values.Select(i => (byte)(i == 0 ? 0 : 1))]),
                _ => throw Unsupported()
            };
        }

        bool inclusive = schema.Name == "range";
        var first = arguments.Get("start") ?? new AtenInteger("start", 0);
        var end = arguments.Get("end") ?? throw Invalid();
        var step = arguments.Get("step") ?? new AtenInteger("step", 1);
        bool integers = first is AtenInteger && end is AtenInteger && step is AtenInteger;
        if (type == ScalarType.Int64 || type == null && !inclusive && integers)
        {
            if (!integers) throw Unsupported();
            return new ArithmeticRange(((AtenInteger)first).Value, ((AtenInteger)end).Value,
                ((AtenInteger)step).Value, inclusive);
        }

        if (type is not (null or ScalarType.Float32)) throw Unsupported();
        // Preserve the host's extent calculation, including the default integer step.
        double start = Number(first), stop = Number(end), increment = Number(step);
        var result = new ArithmeticRange((float)start, (float)stop, (float)increment, inclusive);
        double width = (stop - start) / increment;
        if ((inclusive ? Math.Floor(width) + 1 : Math.Ceiling(width)) != result.Count)
            throw Unsupported();
        return result;

        static double Number(AtenArgument value) => value switch
        {
            AtenInteger integer when integer.Value is >= -16777216 and <= 16777216 => integer.Value,
            AtenNumber real when double.IsFinite(real.Value) => real.Value,
            _ => throw Unsupported()
        };
    }

    private static DenseFill NewTensor(string name, ScalarType source, AtenArguments arguments)
    {
        if (arguments.Flag("pin_memory") || arguments.Get("layout") is not (null or AtenNone) ||
            arguments.Get("device") is not (null or AtenNone)) throw Unsupported();
        var type = arguments.Get("dtype") is AtenType explicitType ? explicitType.Value : source;
        var shape = arguments.Axes("size");
        AtenArgument? scalar = name switch
        {
            "new_full" => arguments.Get("fill_value"),
            "new_ones" => new AtenInteger("fill_value", 1),
            "new_zeros" => new AtenInteger("fill_value", 0),
            _ => throw Invalid()
        };
        return Filled(shape, type, scalar);
    }

    private static DenseFill Filled(long[] shape, ScalarType type, AtenArgument? scalar)
    {
        if (shape.Length > 32 || shape.Any(n => n is < 1 or > int.MaxValue)) throw Unsupported();
        if (scalar is AtenFlag flag) scalar = new AtenInteger(flag.Name, flag.Value ? 1 : 0);
        return (type, scalar) switch
        {
            (ScalarType.Float32, _) => new DenseFill(shape, FloatLiteral(scalar)),
            (ScalarType.Int64, AtenInteger integer) => new DenseFill(shape, integer.Value),
            (ScalarType.Bool, AtenInteger number) => new DenseFill(shape, number.Value != 0),
            (ScalarType.Bool, AtenNumber real) => new DenseFill(shape, real.Value != 0),
            _ => throw Unsupported()
        };
    }
}
