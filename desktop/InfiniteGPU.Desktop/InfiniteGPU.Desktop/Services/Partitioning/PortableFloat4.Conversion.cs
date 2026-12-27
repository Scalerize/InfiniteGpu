using System;
using System.Collections.Generic;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class PortableFloat4
{
    private readonly Dictionary<float, string> _scalars = [];
    private readonly List<TensorProto> _constants = [];
    private string? _table;

    // A shared Constant node would create an activation from one PC to all
    // other consumers. Initializers are stored and charged in each using stage.
    private string Store(TensorProto tensor)
    {
        tensor.Name = names.Fresh("conversion");
        _constants.Add(tensor);
        return tensor.Name;
    }

    private string Scalar(float value)
    {
        if (!_scalars.TryGetValue(value, out var key))
            _scalars[value] = key = Store(new TensorProto { DataType = 1, FloatData = { value } });
        return key;
    }

    private static bool Floating(int type) => type is 1 or 10 or 16;

    private static string ToFloat(OnnxExpression expr, string value, int type) =>
        type == 1 ? value : expr.Cast(value, 1);

    private static void FloatingResult(OnnxExpression expr, string value, string output, int type)
    {
        if (type == 1) expr.Assign(output, "Identity", [value]);
        else expr.Assign(output, "Cast", [value], OnnxExpression.Integer("to", type));
    }

    private string Decode(OnnxExpression expr, string lanes)
    {
        // Use the ordinary UINT4 unpacker, including its odd final lane. Keep
        // the INT32 indices and both dense temporaries visible to the planner.
        _table ??= Store(new TensorProto
        {
            DataType = 1, Dims = { 16 },
            FloatData =
            {
                0, .5f, 1, 1.5f, 2, 3, 4, 6,
                BitConverter.Int32BitsToSingle(int.MinValue), -.5f, -1, -1.5f, -2, -3, -4, -6
            }
        });
        string indices = expr.Cast(expr.Cast(lanes, 1), 6);
        return expr.Call("Gather", [_table, indices]);
    }

    private void Encode(OnnxExpression expr, string value, string output)
    {
        // Binary steps are 1/2, 1 and 2. Each code interval has an even
        // origin, so ONNX Round implements ties-to-even at every midpoint.
        string zero = Scalar(0), two = Scalar(2), four = Scalar(4), sign = Scalar(8);
        string magnitude = expr.Call("Min", [expr.Call("Abs", [value]), Scalar(6)]);
        string small = expr.Call("Less", [magnitude, two]);
        string large = expr.Call("GreaterOrEqual", [magnitude, four]);
        string factor = expr.Call("Where", [small, two,
            expr.Call("Where", [large, Scalar(.5f), Scalar(1)])]);
        string origin = expr.Call("Where", [small, zero, expr.Call("Where", [large, four, two])]);
        string level = expr.Call("Add", [expr.Call("Round", [expr.Call("Mul", [magnitude, factor])]), origin]);

        // Less(x,0) detects -infinity. Less(1/x,0) also detects -0. The ONNX
        // reference for E2M1 maps NaN to code 8 (a negative zero, not a NaN).
        string negative = expr.Call("Or", [expr.Call("Less", [value, zero]),
            expr.Call("Less", [expr.Call("Reciprocal", [value]), zero])]);
        string bits = expr.Call("Add", [level, expr.Call("Where", [negative, sign, zero])]);
        bits = expr.Call("Where", [expr.Call("IsNaN", [value]), sign, bits]);
        expr.Assign(output, "Cast", [bits], OnnxExpression.Integer("to", Storage));
    }
}
