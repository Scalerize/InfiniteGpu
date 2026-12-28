using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Prove the lineage of an opaque forward reserve before eliminating it.
/// The isolated reader repeats every test. No opaque bytes, aliases or caller
/// assertions about the reserve are trusted.</summary>
internal static class FxLayerAdjoints
{
    private const int Ports = RecurrentAdjoint.Ports;

    // oneDNN returns dX, dWi, dWh, dBi, dBh, dH, dC. The common operation
    // is in canonical argument order dX, dH, dC, dWi, dWh, dBi, dBh.
    private static int Destination(string name,int projection) => name == "mkldnn_rnn_layer_backward"
        ? projection switch { 0 => 0, 1 => 5, 2 => 6, _ => projection-2 }
        : projection;

    internal static (int[][] Fields,int ListStart,int ListCount) Emit(FxAtenCall call,int inputCount,
        List<FxStep> steps,Action<Dictionary<int,int>> replace)
    {
        var schema = call.Resolve();
        int start = inputCount + steps.Count;
        if (call.Output != 0 || call.Map != null || steps.Count + Ports > Runtime.TensorRegion.MaximumSteps ||
            call.Slots.Length != AtenOperations.LayerOperands(schema) || call.Slots.Any(s => (uint)s >= start))
            throw Invalid();
        var versions = new Dictionary<int,int>();
        for (int i = 0; i < Ports; ++i)
        {
            var next = new FxStep(FxOp.Aten,call.Slots[0],Call:call with { Output=i });
            next.Validate(start+i);
            steps.Add(next);
            if (schema.WritesState && !versions.TryAdd(call.Slots[call.Slots.Length-Ports+Destination(call.Name,i)],start+i))
                throw Invalid();
        }
        if (schema.WritesState) replace(versions);
        return call.Name switch
        {
            "mkldnn_rnn_layer_backward" =>
                ([[start],[start+3],[start+4],[start+5],[start+6],[start+1],[start+2]],0,0),
            "lstm_mps_backward" => ([[start],[start+1,start+2],[start+3,start+4,start+5,start+6]],1,2),
            _ => ([[start],[start+1],[start+2],[start+3,start+4,start+5,start+6]],3,1)
        };
    }

    internal static void ProveWrites(FxRegion region,int first,FxAtenCall call,
        Dictionary<int,FxPrivateWrites.Replacement> rewritten,Action<int,int> use)
    {
        int arity = call.Slots.Length-Ports;
        if (arity <= 0 || first > region.Steps.Count-Ports || call.Output != 0) throw Invalid();
        var reads = call.Slots[..arity];
        int start = region.InputCount + first;
        foreach (int slot in reads) use(slot,start);
        for (int p = 0; p < Ports; ++p)
        {
            int target = call.Slots[arity+Destination(call.Name,p)];
            if (target < region.InputCount || target >= start || reads.Contains(target) ||
                region.Steps[target-region.InputCount].Call is not
                    { Name: "clone", Map: null, Overload: "", Slots: [var original], Arguments.Values.Length: 0 } ||
                !reads.Contains(original)) throw Invalid();
            use(target,start+p);
            rewritten.Add(start+p,new(call with { Slots=reads, Overload="", Output=p },target,true));
        }
    }

    internal static Dictionary<int,int[]>? Verify(FxRegion region,RegionPhase phase,ref HashSet<int>? fused,
        CancellationToken token)
    {
        if (!region.Steps.Any(s => s.Call != null && AtenOperations.ForwardLayer(s.Call.Name) != null)) return null;
        if (phase != RegionPhase.Inference) throw Invalid();
        var sites = new Dictionary<int,int[]>();
        var reservations = new HashSet<int>();
        for (int i = 0; i < region.Steps.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            var backward = region.Steps[i].Call;
            if (backward == null || AtenOperations.ForwardLayer(backward.Name) is not { } name) continue;
            int first = i + region.InputCount;
            ValidateGroup(region,first,backward,Ports);
            var b = backward.Slots;
            bool apple = name == "_lstm_mps", oneDnn = name == "mkldnn_rnn_layer";
            int producer = apple ? checked(b[3]-3) : oneDnn ? b[7] : b[8];
            if (producer < region.InputCount || producer >= first ||
                region.Steps[producer-region.InputCount].Call is not { Overload: "" } forward ||
                forward.Name != name || forward.Slots.Length != 7 || !reservations.Add(producer)) throw Invalid();
            int ports = forward.Resolve().Outputs.Length;
            if (producer+ports > first) throw Invalid();
            ValidateGroup(region,producer,forward,ports);
            // The producer validates gate layout, dense one-layer geometry,
            // direction, no dropout, no projected state and no packed batch.
            var options = backward.Arguments.Values;
            if (!forward.Arguments.Values.Contains(new AtenFlag("train",true)) ||
                !FxPrivateWrites.SameSettings([.. forward.Arguments.Values.OrderBy(a => a.Name,StringComparer.Ordinal)],
                    [.. options.Where(a => a.Name != "output_mask").OrderBy(a => a.Name,StringComparer.Ordinal)]) ||
                !apple && !oneDnn && !options.OfType<AtenIntegers>().Any(a => a is {Name:"output_mask",Values:[1,1,1,1]}))
                throw Invalid();

            var f = forward.Slots;
            int[] originals;
            int[] upstream;
            if (apple)
            {
                if (b[3] != producer+3 || b[4] != producer+4 || b[6] != producer+5 ||
                    f[0] != b[5] || !f.AsSpan(1).SequenceEqual(b.AsSpan(7,6))) throw Invalid();
                originals = f;
                upstream = b[..3];
            }
            else
            {
                if (oneDnn)
                {
                    if (!f.AsSpan().SequenceEqual(b.AsSpan(0,7)) || b[8] != producer+1 ||
                        b[9] != producer+2 || b[13] != producer+3) throw Invalid();
                    upstream = b[10..13];
                }
                else
                {
                    if (!f.AsSpan(0,5).SequenceEqual(b.AsSpan(0,5)) ||
                        !f.AsSpan(5).SequenceEqual(b.AsSpan(6,2)) || b[5] != producer+4 || b[12] != producer+3)
                        throw Invalid();
                    upstream = b[9..12];
                }
                originals = [f[0],f[5],f[6],f[1],f[2],f[3],f[4]];
            }
            if (upstream.Any(s => s >= producer)) throw Invalid();
            int[] operands = [..originals,..upstream];
            for (int p = 0; p < Ports; ++p) sites.Add(first+p,operands);

            // If other readers need the actual sequence or states, retain the
            // forward call. A standalone adjoint instead recomputes them once.
            bool Visible(int slot) => (uint)(slot-producer) < 3;
            bool retained = region.Outputs.Any(Visible);
            for (int j = i+Ports; j < region.Steps.Count && !retained; ++j)
            {
                var s = region.Steps[j];
                retained = s.Call?.Slots.Any(Visible) ?? (Visible(s.Input) || s.Other is int other && Visible(other));
            }
            for (int j = producer + ports - region.InputCount; j < i && !retained; ++j)
            {
                var s = region.Steps[j];
                retained = s.Call?.Slots.Any(Visible) ?? (Visible(s.Input) || s.Other is int other && Visible(other));
            }
            if (!retained)
                for (int p = 0; p < 3; ++p) (fused ??= []).Add(producer+p);
            i += Ports-1;
        }
        return sites;
    }

    private static void ValidateGroup(FxRegion region,int start,FxAtenCall first,int count)
    {
        int origin = start - region.InputCount;
        if (origin < 0 || origin > region.Steps.Count-count || first.Output != 0 || first.Map != null ||
            first.Slots.Any(s => (uint)s >= start)) throw Invalid();
        for (int p = 0; p < count; ++p)
        {
            var step = region.Steps[origin+p];
            step.Validate(start+p);
            if (step.Call is not { Map: null, Parts: 0 } sibling || sibling.Name != first.Name ||
                sibling.Overload != first.Overload || sibling.Output != p ||
                !sibling.Slots.AsSpan().SequenceEqual(first.Slots) ||
                !FxPrivateWrites.SameSettings(sibling.Arguments.Values,first.Arguments.Values)) throw Invalid();
        }
    }

    internal static AtenBinding Bind(FxAtenCall call,TensorSpec[] inputs)
    {
        var op = new RecurrentAdjoint(call.Output);
        return new(op,[.. Enumerable.Range(0,inputs.Length)],[],RegionShapes.Infer(op,inputs));
    }

    private static NotSupportedException Invalid() =>
        new("LSTM gradients require the original inputs and the exclusive reserve of one matching forward layer.");
}
