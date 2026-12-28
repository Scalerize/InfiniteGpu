using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // The CellParamsBase list is lowered from pairs of private producers.
    // input_legacy and data_legacy unconditionally throw in PyTorch 2.10.
    // Only an imported graph proving the old packs can be converted.
    public const string LayerPackFormat = "linear_prepack_fp16";
    public static bool IsQuantizedLayer(string name) => name is "quantized_gru" or "quantized_lstm";

    public static bool IsTensorListLayer(LibrarySchema schema) =>
        IsQuantizedLayer(schema.Name) && schema.Overload is "data_legacy" or "input_legacy";

    private static AtenBinding BindRecurrent(LibrarySchema schema, OperationKind kind, IReadOnlyList<TensorSpec> inputs,
        AtenArguments arguments, int output)
    {
        bool cell = schema.Name.EndsWith("_cell", StringComparison.Ordinal);
        bool packed = schema.Overload == "data";
        bool lstm = kind == OperationKind.LSTM;
        int state = packed ? 2 : 1;
        if (inputs.Count <= state || inputs[state].Dimensions.IsEmpty) throw Invalid();
        long width = inputs[state].Dimensions[^1];
        long layers = cell ? 1 : arguments.Integer("num_layers");
        if (width > int.MaxValue / (2 * RecurrentLayer.GateCount(kind)) || layers is < 1 or > 32) throw Invalid();
        if (!cell)
        {
            // Evaluation ignores dropout. In training, stacked dropout would need a tracked random stream.
            double dropout = arguments.Number("dropout", double.NaN);
            if (!double.IsFinite(dropout) || dropout is < 0 or > 1) throw Invalid();
            if (arguments.Flag("train") && dropout > 0 && layers > 1) throw Unsupported();
        }

        bool bias = cell ? inputs.Count == (lstm ? 7 : 6) : arguments.Flag("has_biases");
        bool half = IsQuantizedLayer(schema.Name);
        if (half && (schema.Overload is not ("input" or "data") || !bias || arguments.Flag("train") ||
            arguments.Flag("use_dynamic") || arguments.Get("params") is not AtenText { Value: LayerPackFormat } ||
            arguments.Get("dtype") is not (null or AtenNone or AtenType { Value: ScalarType.Float16 })))
            throw Unsupported();
        var ports = new RecurrentPorts(bias, packed, true, lstm, false);
        var op = new RecurrentLayer(kind, (int)width, ports,
            arguments.Flag("bidirectional") ? RecurrentDirection.Bidirectional : RecurrentDirection.Forward,
            arguments.Flag("batch_first"), (RecurrentOutput)(cell ? output + 1 : output),
            cell ? RecurrentLayout.Cell : packed ? RecurrentLayout.Packed : RecurrentLayout.Stacked,
            (int)layers, relu: schema.Name is "rnn_relu" or "rnn_relu_cell", linearBeforeReset: kind == OperationKind.GRU,
            halfWeights: half);
        return new(op, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(op, [.. inputs]));
    }
}
