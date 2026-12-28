using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Elide the private cuDNN weight layout only inside its matching LSTM.
/// Native flattening retargets the source storages even on the apparently pure
/// schema. We therefore require four fresh, distinct and unobserved clones.
/// Neither side of the pipe accepts a packed input or exports packed bytes.</summary>
internal static class FxLayerPacking
{
    internal static FxRegion Fold(FxRegion region,List<TensorSpec> inputs,RegionPhase phase)
    {
        if (!region.Steps.Any(s => s.Call?.Name is AtenOperations.LayerPack or AtenOperations.LayerState)) return region;
        if (phase != RegionPhase.Inference || inputs.Count != 7 ||
            region.Steps.Count is < 10 or > 16 || inputs.Any(x =>
                x.Type != ScalarType.Float32 || x.IsAffineQuantized || x.VariableAxis != null))
            throw Invalid();

        const int weightCount = 4;
        const int projectionCount = 5;
        int n = region.InputCount;
        FxAtenCall Read(int position,string name,int projection = 0)
        {
            if ((uint)position >= region.Steps.Count) throw Invalid();
            var step = region.Steps[position];
            step.Validate(n+position);
            if (step.Call is not { Map: null, Parts: 0 } call || call.Output != projection ||
                call.Name != name || call.Overload != "" &&
                    name is not (AtenOperations.LayerPack or AtenOperations.LayerState))
                throw Invalid();
            return call;
        }

        int[] raw = new int[weightCount];
        for (int i = 0; i < weightCount; ++i)
        {
            if (Read(i,"clone") is not { Slots: [var source], Arguments.Values.Length: 0 } ||
                source >= n) throw Invalid();
            raw[i] = source;
        }

        bool write = region.Steps[weightCount].Call?.Name == "new_zeros";
        int pack = write ? weightCount+1 : weightCount;
        if (write && (Read(weightCount,"new_zeros") is not
                { Slots: [var template], Arguments.Values: [AtenIntegers { Name: "size", Values: [0] }] } ||
                template >= n)) throw Invalid();
        var packing = Read(pack,AtenOperations.LayerPack);
        if (packing.Resolve().WritesState != write || packing.Slots.Length != pack) throw Invalid();
        for (int i = 0; i < pack; ++i)
            if (packing.Slots[i] != n+i) throw Invalid();

        int first = pack+1;
        int? dropout = null;
        if (region.Steps[first].Call?.Name is "new_zeros" or AtenOperations.LayerState)
        {
            bool destination = region.Steps[first].Call?.Name == "new_zeros";
            if (destination)
            {
                var scratch = Read(first++,"new_zeros");
                if (scratch.Slots is not [var templateSlot] || templateSlot >= n ||
                    scratch.Arguments.Values is not [AtenIntegers { Name: "size", Values:[0] },
                        AtenType { Name: "dtype", Value: ScalarType.UInt8 }]) throw Invalid();
            }
            dropout = n+first;
            var init = Read(first++,AtenOperations.LayerState);
            // cuDNN initialization requires train=true and nonzero probability.
            // The state is seeded explicitly, and the consuming descriptor
            // selects set_no_dropout. Neither RNG bytes nor hardware state flow out.
            var attributes = init.Arguments.Values;
            if (!attributes.Contains(new AtenFlag("train",true)) ||
                !attributes.Any(a => a is AtenNumber {Name:"dropout",Value: > 0 and < 1} p &&
                    (float)p.Value is > 0 and < 1) ||
                !attributes.Any(a => a is AtenInteger {Name:"dropout_seed",Value: >= 0}) ||
                init.Resolve().WritesState != destination ||
                (destination ? init.Slots is not [var outputBuffer] || outputBuffer != dropout-1 :
                    init.Slots.Length != 0 || !attributes.Contains(new AtenText("device","cuda")) ||
                    !attributes.Contains(new AtenType("dtype",ScalarType.UInt8)) ||
                    attributes.Contains(new AtenFlag("pin_memory",true))))
                throw Invalid();
        }
        var layer = Read(first,"_cudnn_rnn");
        var settings = packing.Arguments;
        if (layer.Slots is not [var x,_,_,_,_,var buffer,var hidden,var cell,..] ||
            (dropout.HasValue ? layer.Slots.Length != 9 || layer.Slots[8] != dropout : layer.Slots.Length != 8) ||
            buffer != n+pack || x >= n || hidden >= n || cell >= n ||
            !layer.Slots.AsSpan(1,weightCount).SequenceEqual(packing.Slots.AsSpan(0,weightCount)) ||
            inputs[x].Dimensions is not [_,_,var width] || !settings.Values.Contains(new AtenInteger("input_size",width)) ||
            settings.Values.Any(a => a.Name != "input_size" && !layer.Arguments.Values.Contains(a)))
            throw Invalid();

        // Remap only the dense projections. The normal layer adapter checks all
        // IFCO dimensions, configuration and dtype restrictions after folding.
        int[] operands = [x,..raw,hidden,cell];
        if (operands.Distinct().Count() != n) throw Invalid();
        var steps = new List<FxStep>(projectionCount+3);
        for (int p = 0; p < projectionCount; ++p)
        {
            var sibling = Read(first+p,layer.Name,p);
            if (!sibling.Slots.AsSpan().SequenceEqual(layer.Slots) ||
                !FxPrivateWrites.SameSettings(sibling.Arguments.Values,layer.Arguments.Values))
                throw Invalid();
            steps.Add(new(FxOp.Aten,x,Call:sibling with { Slots=operands }));
        }

        int Visible(int slot)
        {
            int output = slot - first;
            if (output < n || output >= n+steps.Count || output == n+3 || output == n+4) throw Invalid();
            return output;
        }
        for (int i = first+projectionCount; i < region.Steps.Count; ++i)
        {
            if (Read(i,"clone") is not { Slots: [var source], Arguments.Values.Length: 0 }) throw Invalid();
            int value = Visible(source);
            steps.Add(new(FxOp.Aten,value,Call:new("clone","",[value],new())));
        }
        return region with { Steps=steps, Outputs=[..region.Outputs.Select(Visible)] };
    }

    private static NotSupportedException Invalid() =>
        new("Only four private weight clones used exclusively by the matching cuDNN LSTM can be flattened.");
}
