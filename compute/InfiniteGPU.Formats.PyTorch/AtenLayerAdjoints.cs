using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Exact low-level schemas. Their hidden state is never accepted directly
    // by BindCall. The bridge first proves the matching layer invocation.
    public static string? ForwardLayer(string name) => name switch
    {
        "_cudnn_rnn_backward" => "_cudnn_rnn",
        "miopen_rnn_backward" => "miopen_rnn",
        "lstm_mps_backward" => "_lstm_mps",
        "mkldnn_rnn_layer_backward" => "mkldnn_rnn_layer",
        _ => null
    };

    internal static LibrarySchema? LayerGradientTarget(LibrarySchema schema)
    {
        if (ForwardLayer(schema.Name) is not { } forward || schema.Overload is not ("" or "out") ||
            !ReferenceEquals(schema,Resolve(schema.Name,schema.Overload)) ||
            Resolve(schema.Name,"") is not { WritesState: false } pure) return null;
        int ports = forward switch { "mkldnn_rnn_layer" => 7, "_lstm_mps" => 3, _ => 4 };
        if (pure.Outputs.Length != ports) return null;
        if (ReferenceEquals(pure,schema)) return pure;
        if (!schema.WritesState || schema.Inputs.Length != pure.Inputs.Length + ports ||
            !schema.Inputs.AsSpan()[..^ports].SequenceEqual(pure.Inputs) ||
            !schema.Attributes.SequenceEqual(pure.Attributes) ||
            schema.Outputs.Length != (ports == 7 ? ports : 0)) return null;
        for (int i = 0; i < ports; ++i)
        {
            var target = schema.Inputs[pure.Inputs.Length+i];
            if (!target.Out || target.Alias?.Write != true || target.Name != "out"+i ||
                target.List != pure.Outputs[i].List) return null;
        }
        return pure;
    }

    public static int LayerOperands(LibrarySchema schema) =>
        (schema.Name == "mkldnn_rnn_layer_backward" ? 14 : 13) +
        (schema.WritesState ? RecurrentAdjoint.Ports : 0);
}
