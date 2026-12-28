using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.PythonBridge;

/// <summary>Convert the static INT8 Tensor[] profile of aten/src/ATen/native/RNN.cpp
/// in PyTorch 1.9. Only a closed FX subgraph carries evidence of the two packing
/// operations. Never call a removed eager implementation or accept opaque bytes.</summary>
internal static class FxLayerImport
{
    internal static Region? Convert(FxRegion source, List<TensorSpec> types, List<byte[]> data,
        RegionPhase phase, long budget, CancellationToken token)
    {
        if (!source.Steps.Any(s => s.Call is { Overload: "data_legacy" or "input_legacy" } c &&
            AtenOperations.IsQuantizedLayer(c.Name))) return null;
        if (phase != RegionPhase.Inference || source.Steps.Count is not (4 or 5)) throw Invalid();
        int n = source.InputCount;
        FxAtenCall Read(int position)
        {
            var step = source.Steps[position];
            step.Validate(n + position);
            return step.Call is { Map: null, Parts: 0 } c ? c : throw Invalid();
        }

        var layer = Read(2);
        if (!AtenOperations.IsTensorListLayer(layer.Resolve())) throw Invalid();
        bool lstm = layer.Name == "quantized_lstm", packed = layer.Overload == "data_legacy";
        int states = packed ? 2 : 1, parameters = states + (lstm ? 2 : 1), outputs = lstm ? 3 : 2;
        if (layer.Slots.Length != parameters + 12 || n != parameters + 10 ||
            source.Steps.Count != outputs + 2 || source.Outputs.Count != outputs ||
            layer.Arguments.Values.Any(a => a switch
            {
                AtenFlag { Name: "has_biases" } flag => !flag.Value,
                AtenFlag { Name: "train" or "bidirectional" or "batch_first" or "use_dynamic" } flag => flag.Value,
                AtenNumber { Name: "dropout", Value: 0 } or AtenInteger { Name: "num_layers", Value: 1 }
                    or AtenNone { Name: "dtype" } => false,
                _ => true
            })) throw Invalid();
        int[] slots = layer.Slots;
        for (int i = 0; i < outputs; ++i)
        {
            var projection = Read(2 + i);
            if (source.Outputs[i] != n + 2 + i || projection.Name != layer.Name ||
                projection.Overload != layer.Overload || projection.Output != i ||
                !projection.Slots.AsSpan().SequenceEqual(slots) ||
                !projection.Arguments.Values.AsSpan().SequenceEqual(layer.Arguments.Values)) throw Invalid();
        }
        // Parameters are W_i, W_h, b_i, b_h, pack_i, pack_h, offsets_i, offsets_h,
        // scale_i, scale_h, zero_i, zero_h. No consumer other than this one tuple.
        int Field(int index) => slots[parameters + index];
        for (int side = 0; side < 2; ++side)
            if (Read(side) is not { Name: "fbgemm_pack_quantized_matrix", Overload: "", Output: 0,
                    Slots: [var matrix] } || matrix != Field(side) || Field(4 + side) != n + side)
                throw Invalid();
        if (slots.Distinct().Count() != n + 2 || types.Any(t => t.IsAffineQuantized || t.VariableAxis != null))
            throw Invalid();

        var x = types[slots[0]];
        var initial = types[slots[states]];
        if (x.Type != ScalarType.Float32 || initial.Type != ScalarType.Float32 ||
            initial.Dimensions is not [1, var batch, var hidden] || hidden is < 1 or > 512 || batch is < 1 or > 128 ||
            lstm && !initial.Matches(types[slots[states + 1]]) ||
            x.Dimensions.Length != (packed ? 2 : 3) || x.Dimensions[^1] is < 1 or > 512) throw Invalid();
        long frames = packed ? x.Dimensions[0] / batch : x.Dimensions[0];
        if (frames is < 1 or > 16 || x.Dimensions[^2] != (packed ? frames * batch : batch)) throw Invalid();
        if (packed)
        {
            if (types[slots[1]] is not { Type: ScalarType.Int64, Dimensions: [var length] } || length != frames ||
                MemoryMarshal.Cast<byte,long>(data[slots[1]].AsSpan()).ContainsAnyExcept(batch)) throw Invalid();
        }

        var specs = new List<TensorSpec>(n);
        var values = new List<byte[]>(n);
        int Input(int slot)
        {
            specs.Add(types[slot]);
            values.Add(data[slot]);
            return specs.Count - 1;
        }
        int stream = Input(slots[0]), h0 = Input(slots[states]), c0 = lstm ? Input(slots[states+1]) : -1;
        var projections = new (PortableOperation Product, int[] Parameters)[2];
        for (int side = 0; side < 2; ++side)
        {
            int scale = Field(8 + side), zero = Field(10 + side);
            if (types[scale].Type != ScalarType.Float32 || types[scale].Dimensions is not ([] or [1]) ||
                types[zero].Dimensions is not ([] or [1])) throw Invalid();
            long point = types[zero].Type switch
            {
                ScalarType.Int32 => BitConverter.ToInt32(data[zero]),
                ScalarType.Int64 => BitConverter.ToInt64(data[zero]),
                _ => throw Invalid()
            };
            int matrix = Input(Field(side)), offsets = Input(Field(6 + side)), bias = Input(Field(2 + side));
            var pack = Read(side);
            var product = AtenOperations.BindByteProduct(pack.Resolve(), pack.Arguments,
                AtenOperations.Resolve("fbgemm_linear_int8_weight_fp32_activation", "")!,
                new(new AtenNumber("weight_scale",BitConverter.ToSingle(data[scale])),
                    new AtenInteger("weight_zero_point",point)),
                [side == 0 ? x : initial,specs[matrix],specs[offsets],specs[bias]]);
            if (product.Result.Dimensions[^1] != hidden * (lstm ? 4 : 3)) throw Invalid();
            int first = specs.Count;
            foreach (var literal in product.Constants)
            {
                specs.Add(new(literal.Type,[]));
                values.Add(literal.Bytes);
            }
            projections[side] = (product.Operation,[matrix,offsets,bias,first,first+1]);
        }

        var steps = new List<RegionStep>();
        int Emit(PortableOperation op, params int[] operands)
        {
            steps.Add(new(op,[..operands]));
            return specs.Count + steps.Count - 1;
        }
        int Affine(int value,int side) => Emit(projections[side].Product,[value,..projections[side].Parameters]);
        int Initial(int state) => Emit(new SliceOperation(3,[0],[1],[0],[1],true),state);
        int h = Initial(h0), c = lstm ? Initial(c0) : -1;
        // FullLayer and PackedLayer quantize the entire input once on CPU.
        // The recurrent projection uses a fresh activation range on every frame.
        int projected = Affine(stream,0);
        int[] sequence = new int[(int)frames];
        for (int t = 0; t < sequence.Length; ++t)
        {
            token.ThrowIfCancellationRequested();
            var select = packed ? new SliceOperation(2,[t*batch],[(t+1)*batch],[0],[1]) :
                new SliceOperation(3,[t],[t+1],[0],[1],true);
            int left = Emit(select,projected), right = Affine(h,1);
            if (lstm)
            {
                int[] cell = [left,right,h,c];
                h = Emit(new MatrixRoutine(MatrixFunction.LstmCell),cell);
                c = Emit(new MatrixRoutine(MatrixFunction.LstmCell,1),cell);
            }
            else h = Emit(new MatrixRoutine(MatrixFunction.GruCell),left,right,h);
            sequence[t] = h;
        }

        var stack = new AxisOperation(OperationKind.Stack,0);
        int y = Emit(packed ? new AxisOperation(OperationKind.Concat,0) : stack,sequence);
        int next = Emit(stack,h);
        int[] results = lstm ? [y,next,Emit(stack,c)] : [y,next];
        var region = new Region(specs,steps,results,budget,token);
        data.Clear();
        data.AddRange(values);
        return region;
    }

    private static NotSupportedException Invalid() =>
        new("Expected an isolated forward INT8 layer with two private packs and the static twelve-tensor layout.");
}
