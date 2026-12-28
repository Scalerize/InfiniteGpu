using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal readonly record struct RecurrentCellLayout
{
    internal TensorSpec Output { get; }
    internal long Width { get; }
    internal long Workspace { get; }
    internal long Work { get; }

    internal RecurrentCellLayout(RecurrentCellStep op, TensorSpec[] inputs)
    {
        int state = op.Kind == OperationKind.CellUpdate ? 2 : 0;
        if (!op.Accepts(inputs.Length) || inputs.Any(x => x.Type != ScalarType.Float32) ||
            inputs[state].Dimensions is not [var rows, var width]) throw Invalid();
        var expected = Operands(op, rows, width);
        for (int i = 0; i < inputs.Length; ++i)
            if (!expected[i].Dimensions.AsSpan().SequenceEqual(inputs[i].Dimensions.AsSpan())) throw Invalid();
        Width = width;
        long group = checked((op.Gru ? 3 : 4) * width);
        var hidden = inputs[state];
        Output = op.Variant switch
        {
            CellVariant.Gru or CellVariant.Lstm => op.Projection == op.Ports - 1
                ? new(ScalarType.Float32, [rows, checked((op.Gru ? 5 : 4) * width)]) : hidden,
            CellVariant.LstmGradientImpl => op.Projection switch
            {
                0 => new(ScalarType.Float32, [rows, group]),
                1 => hidden,
                _ => new(ScalarType.Float32, [group])
            },
            _ => op.Projection switch
            {
                0 or 1 => new(ScalarType.Float32, [rows, group]),
                2 => hidden,
                _ => new(ScalarType.Float32, [group])
            }
        };
        // Include all slices, broadcast adds, temporary gate activations, both
        // concatenations, reductions and scalar/axis constants. The region charges
        // this once per adjacent group and accounts for each live port separately.
        checked
        {
            long planes = op.Variant switch
            {
                CellVariant.Gru or CellVariant.Lstm => 52,
                CellVariant.GruGradient or CellVariant.LstmGradient or CellVariant.LstmGradientImpl => 54,
                _ => 94
            };
            Workspace = hidden.Bytes * planes + 1024;
            Work = rows * width * planes;
        }
    }

    internal static TensorSpec[] Operands(RecurrentCellStep op, long rows, long width)
    {
        long group = checked((op.Gru ? 3 : 4) * width);
        var state = new TensorSpec(ScalarType.Float32, [rows, width]);
        var gates = new TensorSpec(ScalarType.Float32, [rows, group]);
        var bias = new TensorSpec(ScalarType.Float32, [group]);
        return op.Variant switch
        {
            CellVariant.Gru or CellVariant.Lstm => [gates, gates, state, bias, bias],
            CellVariant.GruGradient => [state, new(ScalarType.Float32, [rows, checked(5 * width)])],
            CellVariant.GruDifferentiable => [state, gates, gates, state, bias, bias],
            CellVariant.LstmDifferentiable => [state, state, gates, gates, bias, bias, state, state],
            _ => [state, state, state, state, gates]
        };
    }

    private static InvalidDataException Invalid() => new("Invalid gate, state, bias or saved cell dimensions.");
}
