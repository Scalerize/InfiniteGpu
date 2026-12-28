using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    // Not a general-purpose tensor operation. Only the complete private
    // pack-consume pattern can lower to a dense LSTM.
    public const string LayerPack = "_cudnn_rnn_flatten_weight";
    public const string LayerState = "_cudnn_init_dropout_state";

    private static LibrarySchema? StateTarget(LibrarySchema schema)
    {
        if (schema.Name != LayerState || !ReferenceEquals(schema,Resolve(schema.Name,schema.Overload)) ||
            Resolve(LayerState,"") is not { WritesState: false, Inputs:[], Attributes.Length:7,
                Outputs:[{Type:"Tensor",Alias:null}] } pure) return null;
        if (ReferenceEquals(pure,schema)) return pure;
        return schema is { Overload: "out", WritesState:true, Inputs:[{Name:"out",Out:true,Alias.Write:true}],
            Outputs:[{Type:"Tensor",Alias.Write:true}] } && schema.Attributes.AsSpan().SequenceEqual(pure.Attributes.AsSpan(0,3))
                ? pure : null;
    }

    private static LibrarySchema? PackTarget(LibrarySchema schema)
    {
        if (schema.Name != LayerPack || !ReferenceEquals(schema,Resolve(schema.Name,schema.Overload)) ||
            Resolve(LayerPack,"") is not { WritesState: false,
                Inputs: [{Name:"weight_arr",List:true,Out:false}],Outputs:[{Type:"Tensor",Alias:null}] } pure)
            return null;
        if (ReferenceEquals(pure,schema)) return pure;
        return schema is { Overload: "out", WritesState:true, Inputs:[_,{Name:"out",Out:true,Alias.Write:true}],
            Outputs:[{Type:"Tensor",Alias.Write:true}] } && schema.Inputs[0] == pure.Inputs[0] &&
            schema.Attributes.SequenceEqual(pure.Attributes) ? pure : null;
    }

    // These are ATen entry points. Even for MIOpen the caller supplies
    // PyTorch IFCO matrices. Native gate shuffling is internal to the library.
    public static bool IsLayerWrapper(string name) =>
        name is "mkldnn_rnn_layer" or "_lstm_mps" or "_cudnn_rnn" or "miopen_rnn";

    private static LibrarySchema? LayerTarget(LibrarySchema schema)
    {
        if (!IsLayerWrapper(schema.Name) || !ReferenceEquals(schema,Resolve(schema.Name,schema.Overload)) ||
            schema.Overload is not ("" or "out")) return null;
        int ports = schema.Name switch { "mkldnn_rnn_layer" => 4, "_lstm_mps" => 6, _ => 5 };
        var pure = Resolve(schema.Name,"");
        if (pure is not { WritesState: false } || pure.Outputs.Length != ports ||
            !pure.Outputs.All(p => p is { Type: "Tensor", Alias: null, Out: false })) return null;
        if (ReferenceEquals(pure,schema)) return pure;
        if (!schema.WritesState || schema.Inputs.Length != pure.Inputs.Length + ports ||
            schema.Outputs.Length != ports || !schema.Inputs.AsSpan()[..^ports].SequenceEqual(pure.Inputs) ||
            !schema.Attributes.SequenceEqual(pure.Attributes)) return null;
        for (int i = 0; i < ports; ++i)
        {
            var target = schema.Inputs[pure.Inputs.Length+i];
            if (target is not { Type: "Tensor", Out: true, Alias.Write: true } || target.Name != "out"+i ||
                schema.Outputs[i] is not { Type: "Tensor", Alias.Write: true } ||
                !target.Alias.Before.SequenceEqual(schema.Outputs[i].Alias!.Before)) return null;
        }
        return pure;
    }

    public static bool PrivateReserve(LibrarySchema schema,int port) =>
        IsLayerWrapper(schema.Name) ? port >= 3 : IsBatchWrapper(schema) && HiddenBatchPort(schema.Name,port);

    public static ScalarType ReserveType(string name,int port) =>
        port == 3 && name != "_lstm_mps" ? ScalarType.UInt8 : ScalarType.Float32;

    private static AtenBinding BindLayerWrapper(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int output)
    {
        args.Validate(schema);
        bool mps = schema.Name == "_lstm_mps";
        bool mkldnn = schema.Name == "mkldnn_rnn_layer";
        if ((uint)output >= 3 || inputs.Count != 7 || args.Flag("reverse") || args.Flag("bidirectional") ||
            args.Flag("batch_first") || args.Integer("num_layers") != 1 || args.Number("dropout",0) != 0 ||
            args.Integer("proj_size") != 0 || !mps && (args.Integer("mode") != 2 ||
                args.Get("batch_sizes") is not AtenIntegers { Values.Length: 0 }) ||
            (mkldnn || mps ? !args.Flag("has_biases") : args.Integer("weight_stride0") != 4))
            throw Unsupported();

        // Inputs are X, [h, c], [W, R, Bi, Br] on MPS. Other calls place
        // parameters before states. Opaque buffers never enter this binding.
        int[] order = mps ? [0,1,2,3,4,5,6] : [0,5,6,1,2,3,4];
        var ordered = Array.ConvertAll(order,i => inputs[i]);
        if (ordered[1].Dimensions is not [1,_,var hidden] || hidden > int.MaxValue/8 ||
            !mps && args.Integer("hidden_size") != hidden || !ordered[1].Matches(ordered[2]))
            throw Invalid();
        var layer = new RecurrentLayer(OperationKind.LSTM, (int)hidden, new(true,false,true,true,false),
            RecurrentDirection.Forward,false,(RecurrentOutput)output,RecurrentLayout.Stacked,1);
        return new(layer,order,[],RegionShapes.Infer(layer,ordered));
    }
}
