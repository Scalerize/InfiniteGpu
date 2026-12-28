using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

public sealed partial class FxBinding
{
    // A native handle is never a tensor port. Both packs must be created
    // locally for the same cell, before its consecutive output projections.
    private sealed record CellStep(FxAtenCall Cell, int[] Slots, int Product)
    {
        internal AtenBinding Bind(FxAtenCall source, TensorSpec[] inputs)
        {
            if (Product < 0)
            {
                var function = source.Name switch
                {
                    "quantized_gru_cell" => MatrixFunction.GruCell,
                    "quantized_lstm_cell" => MatrixFunction.LstmCell,
                    "quantized_rnn_relu_cell" => MatrixFunction.ReluCell,
                    "quantized_rnn_tanh_cell" => MatrixFunction.TanhCell,
                    _ => throw InvalidCell()
                };
                var op = new MatrixRoutine(function, source.Output);
                return new(op, [.. Enumerable.Range(0, inputs.Length)], [], RegionShapes.Infer(op, inputs));
            }
            string suffix = Product == 0 ? "_ih" : "_hh";
            var values = Cell.Arguments.Values;
            if (values.FirstOrDefault(x => x.Name == "scale" + suffix) is not AtenNumber scale ||
                values.FirstOrDefault(x => x.Name == "zero_point" + suffix) is not AtenInteger zero) throw InvalidCell();
            return AtenOperations.BindByteProduct(source.Resolve(), source.Arguments,
                AtenOperations.Resolve("fbgemm_linear_int8_weight_fp32_activation", "")!,
                new(new AtenNumber("weight_scale", scale.Value), new AtenInteger("weight_zero_point", zero.Value)), inputs);
        }

        internal static Dictionary<int, CellStep>? Prove(FxRegion region, RegionPhase phase, CancellationToken token)
        {
            if (!region.Steps.Any(s => s.Call != null && AtenOperations.IsByteCell(s.Call.Name))) return null;
            if (phase != RegionPhase.Inference) throw InvalidCell();
            Dictionary<int, CellStep> path = [];
            for (int i = 0; i < region.Steps.Count; ++i)
            {
                token.ThrowIfCancellationRequested();
                int slot = region.InputCount + i;
                var step = region.Steps[i];
                step.Validate(slot);
                var cell = step.Call;
                if (cell == null || !AtenOperations.IsByteCell(cell.Name))
                {
                    if (cell != null ? Array.Exists(cell.Slots, Private) :
                        Private(step.Input) || step.Other is { } second && Private(second)) throw InvalidCell();
                    continue;
                }

                bool lstm = cell.Name == "quantized_lstm_cell";
                int states = lstm ? 3 : 2;
                if (i < 2 || cell.Output != 0 || cell.Map != null || cell.Overload != "" ||
                    cell.Slots.Length != states + 8 || cell.Slots.Take(states + 4).Any(x => x >= region.InputCount) ||
                    cell.Slots[^2] >= region.InputCount || cell.Slots[^1] >= region.InputCount) throw InvalidCell();

                int first = slot - 2;
                for (int side = 0; side < 2; ++side)
                {
                    int packed = first + side;
                    if (cell.Slots[states + 4 + side] != packed ||
                        region.Steps[i - 2 + side].Call is not
                            { Name: "fbgemm_pack_quantized_matrix", Map: null, Slots: [var weight] } ||
                        weight != cell.Slots[states + side]) throw InvalidCell();
                    path.Add(packed, new(cell, [cell.Slots[side], weight,
                        cell.Slots[states + 6 + side], cell.Slots[states + 2 + side]], side));
                }
                int[] operands = lstm ? [first, first + 1, cell.Slots[1], cell.Slots[2]] : [first, first + 1, cell.Slots[1]];
                path.Add(slot, new(cell, operands, -1));
                if (!lstm) continue;
                if (++i >= region.Steps.Count) throw InvalidCell();
                var projected = region.Steps[i];
                projected.Validate(slot + 1);
                if (projected.Call is not { Map: null, Name: "quantized_lstm_cell", Overload: "", Output: 1 } sibling ||
                    !cell.Slots.AsSpan().SequenceEqual(sibling.Slots) ||
                    !cell.Arguments.Values.AsSpan().SequenceEqual(sibling.Arguments.Values)) throw InvalidCell();
                path.Add(slot + 1, new(sibling, operands, -1));
            }
            if (region.Outputs.Any(Private)) throw InvalidCell();
            return path;

            bool Private(int index) => path.TryGetValue(index, out var item) && item.Product >= 0;
        }

        private static NotSupportedException InvalidCell() =>
            new("A quantized cell requires two private weight packs and matching inputs.");
    }
}

