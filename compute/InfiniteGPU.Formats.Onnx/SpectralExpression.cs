using Onnx;

namespace InfiniteGPU.Formats.Onnx;

/// <summary>Lower both submitted graphs and resolved regions with the same framing, resizing
/// and conjugate symmetry rules. CPU kernels accumulate phase in double precision.</summary>
internal sealed class SpectralExpression(NodeProto op, Func<string, int> resolve, OnnxExpression expr,
    long version, int? inputRank, long? components, bool singlePrecision = false)
{
    internal bool Expand() => op.OpType == "STFT" ? Frames() : Transform();

    private int WorkingType => singlePrecision ? 1 : 11;
    private static InvalidDataException Malformed() => new("Malformed Fourier parameters.");
    private bool Has(int i) => op.Input.Count > i && op.Input[i].Length > 0;
    private long Number(string name, long fallback) =>
        op.Attribute.FirstOrDefault(a => a.Name == name) switch
        {
            null => fallback,
            { Type: AttributeProto.Types.AttributeType.Int, HasI: true } value => value.I,
            _ => throw Malformed()
        };

    private bool Flag(string name, long fallback = 0) => Number(name, fallback) switch
    {
        0 => false, 1 => true, _ => throw Malformed()
    };

    private string AsLong(int slot)
    {
        string name = op.Input[slot];
        return resolve(name) switch
        {
            7 => name, 6 => expr.Cast(name, 7), _ => throw Malformed()
        };
    }

    private string Working(string x) => resolve(x) == WorkingType ? x : expr.Cast(x, WorkingType);
    private string Single(string vector) => expr.Call("Squeeze", [vector]);
    private void Result(string x)
    {
        int type = resolve(op.Input[0]);
        if (type == WorkingType) expr.Assign(op.Output[0], "Identity", [x]);
        else expr.Assign(op.Output[0], "Cast", [x], OnnxExpression.Integer("to", type));
    }

    private bool Transform()
    {
        string input = op.Input[0];
        bool one = Flag("onesided"), inverse = Flag("inverse"), real = one && inverse;
        if (inputRank != 2 && !real && !Has(1) && resolve(input) == WorkingType) return false;
        bool old = version < 20;
        long axis = Number("axis", old ? 1 : -2);
        if (!old && Has(2) && resolve(op.Input[2]) is not (0 or 7)) throw Malformed();
        string x = Working(input);
        if (real || Has(1))
        {
            string target = !old && Has(2) ? op.Input[2] : expr.Long(axis);
            x = Resize(x, target, real);
        }

        // Treat [N, components] as one signal. Some kernels interpret two
        // dimensions as an implicit batch with no component dimension.
        string? dynamicAxis = !old && Has(2) ? op.Input[2] : null;
        if (inputRank == 2)
        {
            x = expr.Call("Unsqueeze", [x, expr.Vector(0)]);
            if (axis >= 0) axis = checked(axis + 1);
            if (dynamicAxis != null)
                dynamicAxis = expr.Call("Where", [expr.Call("Less", [dynamicAxis, expr.Long(0)]),
                    dynamicAxis, expr.Call("Add", [dynamicAxis, expr.Long(1)])]);
        }
        string y = Dft(x, axis, dynamicAxis, one && !real, inverse);
        if (real) y = expr.Call("Slice", [y, expr.Vector(0), expr.Vector(1), expr.Vector(-1)]);
        if (inputRank == 2) y = expr.Call("Squeeze", [y, expr.Vector(0)]);
        Result(y);
        return true;
    }

    private string Resize(string x, string axis, bool real)
    {
        string zero = expr.Long(0), one = expr.Long(1), two = expr.Long(2);
        string dims = expr.Call("Shape", [x]);
        // Some shape inference passes fold Size(Shape(signal)) into the
        // number of samples. A known rank is a constant even for dynamic lengths.
        string rank = inputRank is int fixedRank ? expr.Long(fixedRank) : expr.Call("Size", [dims]);
        string bins = expr.Call("Gather", [dims, axis]);
        string n = Has(1) ? AsLong(1) : expr.Call("Mul", [two, expr.Call("Sub", [bins, one])]);
        string indices = expr.Call("Range", [zero, rank, one]);
        string along = expr.Call("Equal", [indices, expr.Call("Mod", [axis, rank])]);
        string right = expr.Call("Where", [along, expr.Call("Sub", [n, bins]), zero]);
        string pads = expr.Concat(expr.Call("Mul", [indices, zero]), right);
        x = expr.Call("Pad", [x, pads]);
        if (!real) return x;

        // The negative frequencies are the conjugates of the positive ones.
        // In the real part of an inverse transform each pair contributes twice
        // its positive component. DC and the even-length Nyquist bin occur once.
        string i = expr.Call("Range", [zero, n, one]);
        string mirror = expr.Call("Sub", [n, i]);
        string paired = expr.Call("And", [expr.Call("Greater", [i, zero]), expr.Call("Less", [i, mirror])]);
        string pattern = expr.Call("Where", [along, n, one]);
        string weights = expr.Call("Where", [paired, two, one]);
        string factors = expr.Cast(expr.Call("Reshape", [weights, pattern]), WorkingType);
        string keep = expr.Call("Reshape", [expr.Call("LessOrEqual", [i, mirror]), pattern]);
        string blank = expr.Constant(singlePrecision
            ? new TensorProto { DataType = 1, FloatData = { 0f } }
            : new TensorProto { DataType = 11, DoubleData = { 0d } });
        return expr.Call("Where", [keep, expr.Call("Mul", [x, factors]), blank]);
    }

    private string Dft(string x, long axis, string? dynamicAxis, bool one, bool inverse)
    {
        var attrs = new List<AttributeProto>();
        if (one) attrs.Add(OnnxExpression.Integer("onesided", 1));
        if (inverse) attrs.Add(OnnxExpression.Integer("inverse", 1));
        if (version < 20) attrs.Add(OnnxExpression.Integer("axis", axis));
        string[] ports = dynamicAxis == null ? [x] : [x, "", dynamicAxis];
        return expr.Call("DFT", ports, attrs.ToArray());
    }

    private bool Frames()
    {
        bool one = Flag("onesided", 1);
        string input = op.Input[0];
        int type = resolve(input);
        bool real = inputRank == 2 || components == 1;
        bool complex = components == 2;
        if (Has(2) && resolve(op.Input[2]) is int windowType && windowType != 0 && windowType != type)
            throw Malformed();
        if (!singlePrecision && (real || type == WorkingType && !complex) && (Has(2) || Has(3)))
        {
            if (type == WorkingType) return false;
            var ports = op.Input.ToArray();
            ports[0] = Working(input);
            if (Has(2)) ports[2] = Working(ports[2]);
            Result(expr.Call("STFT", ports, op.Attribute.ToArray()));
            return true;
        }

        // Real windows multiply both members of a complex pair. Frame starts
        // remain symbolic so a cached program also works for a different signal.
        string start = expr.Long(0), unit = expr.Long(1);
        string size = Single(expr.Extent(input, 1));
        string width = Has(3) ? AsLong(3) : Has(2) ? Single(expr.Extent(op.Input[2], 0)) : size;
        string end = expr.Call("Add", [expr.Call("Sub", [size, width]), unit]);
        string row = expr.Call("Unsqueeze", [expr.Call("Range", [start, end, AsLong(1)]), expr.Vector(1)]);
        string indices = expr.Call("Add", [row, expr.Call("Range", [start, width, unit])]);
        string signal = Working(input);
        if (inputRank == 2) signal = expr.Call("Unsqueeze", [signal, expr.Vector(-1)]);
        string frames = expr.Call("Gather", [signal, indices], OnnxExpression.Integer("axis", 1));
        if (Has(2))
        {
            string window = expr.Call("Unsqueeze", [Working(op.Input[2]), expr.Vector(-1)]);
            frames = expr.Call("Mul", [frames, window]);
        }
        if (singlePrecision)
        {
            // A frame sequence is a batch of independent signals. Keep the transform on
            // axis 1 of a rank-three input, also on providers with no rank-four DFT.
            string batch = expr.Call("Shape", [frames], OnnxExpression.Integer("end", 2));
            string lanes = expr.Call("Shape", [frames], OnnxExpression.Integer("start", 2));
            string packed = expr.Call("Reshape", [frames, expr.Concat(expr.Vector(-1), lanes)]);
            string values = Dft(packed, 1, expr.Long(1), one, false);
            string bins = expr.Call("Shape", [values], OnnxExpression.Integer("start", 1));
            Result(expr.Call("Reshape", [values, expr.Concat(batch, bins)]));
        }
        else Result(Dft(frames, 2, null, one, false));
        return true;
    }
}
