using System;
using System.Collections.Generic;
using System.Linq;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Use the CPU double precision transform for phase accumulation, with a
/// single rounding at the model boundary. Express framing, trimming, padding and
/// inverse real spectra with normal operators so their temporaries are budgeted.</summary>
internal sealed class PortableSpectra(NodeProto op, KernelTypes types, OnnxExpression expr, long version)
{
    internal static bool Expand(NodeProto node, LibrarySchema schema, KernelTypes types, KernelPrecision precision,
        GraphNames names, List<NodeProto> nodes, long version)
    {
        if (types.Resolve(node.Input[0]) is not (1 or 10 or 11 or 16) ||
            !precision.HasCpu(schema, "T1", ScalarType.Float64)) return false;
        var program = new PortableSpectra(node, types, new(node.Domain, names, nodes), version);
        return node.OpType == "STFT" ? program.Frames() : program.Transform();
    }

    private bool Has(int i) => op.Input.Count > i && op.Input[i].Length > 0;
    private long Number(string name, long fallback) =>
        op.Attribute.FirstOrDefault(a => a.Name == name) switch
        {
            null => fallback,
            { Type: AttributeProto.Types.AttributeType.Int, HasI: true } value => value.I,
            _ => throw OnnxFields.Malformed()
        };

    private bool Flag(string name, long fallback = 0) => Number(name, fallback) switch
    {
        0 => false, 1 => true, _ => throw OnnxFields.Malformed()
    };

    private string AsLong(int slot)
    {
        string name = op.Input[slot];
        return types.Resolve(name) switch
        {
            7 => name, 6 => expr.Cast(name, 7), _ => throw OnnxFields.Malformed()
        };
    }

    private string Double(string x) => types.Resolve(x) == 11 ? x : expr.Cast(x, 11);
    private string Single(string vector) => expr.Call("Squeeze", [vector]);
    private void Result(string x)
    {
        int type = types.Resolve(op.Input[0]);
        if (type == 11) expr.Assign(op.Output[0], "Identity", [x]);
        else expr.Assign(op.Output[0], "Cast", [x], OnnxExpression.Integer("to", type));
    }

    private bool Transform()
    {
        string input = op.Input[0];
        bool one = Flag("onesided"), inverse = Flag("inverse"), real = one && inverse;
        bool rankTwo = (types.Shape(input)?.Dim.Count ?? types.FixedDimensions(input)?.Length) == 2;
        if (!rankTwo && !real && !Has(1) && types.Resolve(input) == 11) return false;
        bool old = version < 20;
        long axis = Number("axis", old ? 1 : -2);
        if (!old && Has(2) && types.Resolve(op.Input[2]) is not (0 or 7)) throw OnnxFields.Malformed();
        string x = Double(input);
        if (real || Has(1))
        {
            string target = !old && Has(2) ? op.Input[2] : expr.Long(axis);
            x = Resize(x, target, real);
        }

        // Treat [N, components] as one signal. Some kernels interpret two
        // dimensions as an implicit batch with no component dimension.
        string? dynamicAxis = !old && Has(2) ? op.Input[2] : null;
        if (rankTwo)
        {
            x = expr.Call("Unsqueeze", [x, expr.Vector(0)]);
            if (axis >= 0) axis = checked(axis + 1);
            if (dynamicAxis != null)
                dynamicAxis = expr.Call("Where", [expr.Call("Less", [dynamicAxis, expr.Long(0)]),
                    dynamicAxis, expr.Call("Add", [dynamicAxis, expr.Long(1)])]);
        }
        string y = Dft(x, axis, dynamicAxis, one && !real, inverse);
        if (real) y = expr.Call("Slice", [y, expr.Vector(0), expr.Vector(1), expr.Vector(-1)]);
        if (rankTwo) y = expr.Call("Squeeze", [y, expr.Vector(0)]);
        Result(y);
        return true;
    }

    private string Resize(string x, string axis, bool real)
    {
        string zero = expr.Long(0), one = expr.Long(1), two = expr.Long(2);
        string dims = expr.Call("Shape", [x]);
        string rank = expr.Call("Size", [dims]);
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
        string factors = expr.Cast(expr.Call("Reshape", [weights, pattern]), 11);
        string keep = expr.Call("Reshape", [expr.Call("LessOrEqual", [i, mirror]), pattern]);
        string blank = expr.Constant(new TensorProto { DataType = 11, DoubleData = { 0d } });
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
        int type = types.Resolve(input);
        var shape = types.Shape(input);
        bool real = shape?.Dim.Count == 2 || shape?.Dim is [_, _, { DimValue: 1 }];
        bool complex = shape?.Dim is [_, _, { DimValue: 2 }];
        if (Has(2) && types.Resolve(op.Input[2]) is int windowType && windowType != 0 && windowType != type)
            throw OnnxFields.Malformed();
        if ((real || type == 11 && !complex) && (Has(2) || Has(3)))
        {
            if (type == 11) return false;
            var ports = op.Input.ToArray();
            ports[0] = Double(input);
            if (Has(2)) ports[2] = Double(ports[2]);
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
        string signal = Double(input);
        if (shape?.Dim.Count == 2) signal = expr.Call("Unsqueeze", [signal, expr.Vector(-1)]);
        string frames = expr.Call("Gather", [signal, indices], OnnxExpression.Integer("axis", 1));
        if (Has(2))
        {
            string window = expr.Call("Unsqueeze", [Double(op.Input[2]), expr.Vector(-1)]);
            frames = expr.Call("Mul", [frames, window]);
        }
        Result(Dft(frames, 2, null, one, false));
        return true;
    }
}
