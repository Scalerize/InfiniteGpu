using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

/// <summary>Prove that a local write can be replaced by a functional result before constructing an SSA region.
/// The same check runs on each side of the pipe. No trust bit is serialized with the call.</summary>
internal static class FxPrivateWrites
{
    internal sealed record Replacement(FxAtenCall Call, int Destination, bool EraseOriginal,
        int[]? PrivateState = null);

    internal static Dictionary<int, Replacement>? Prove(FxRegion region, RegionPhase phase, CancellationToken ct)
    {
        if (!region.Steps.Any(step => step.Call?.Resolve().WritesState == true ||
            step.Call?.Name == "_no_grad_embedding_renorm_" ||
            AtenOperations.NeedsPrivateTypedCopy(step.Call?.Name) ||
            step.Call?.Name is "_copy_from" or "_copy_from_and_resize" or "set" or "set_" or "set_data" ||
            step.Call?.Name is "_add_batch_dim" or "_remove_batch_dim" ||
            step.Call is { Name: "set", Overload: "source_Tensor" } ||
            step.Call is { Name: "histogramdd", Overload: "TensorList_bins", Output: > 0 } ||
            step.Call is { Name: "_efficientzerotensor" or "_pack_sequence", Overload: "" } ||
            step.Call is { } transfer && (AtenOperations.IsHostTransfer(transfer.Resolve()) || transfer.Name == "_to_cpu") ||
            step.Call?.Name is "_saturate_weight_to_fp16" or "slice_inverse" or "fbgemm_pack_gemm_matrix_fp16")) return null;
        if (phase != RegionPhase.Inference) throw Unsupported();
        int size = checked(region.InputCount + region.Steps.Count);
        var singleConsumer = new int[size];
        var fresh = new bool[size];
        List<int>? privateConversions = null;
        List<int>? packedCopies = null;
        List<(int Slot, bool FreshBefore, bool FreshAfter)>? privatePairs = null;
        var rewritten = new Dictionary<int, Replacement>();
        foreach (int output in region.Outputs)
        {
            if ((uint)output >= size) throw new InvalidDataException("Unknown FX output.");
            singleConsumer[output] = -1;
        }
        for (int i = 0; i < region.Steps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            int current = region.InputCount + i;
            var step = region.Steps[i];
            step.Validate(current);
            if (step.Call is { } call)
            {
                var schema = call.Resolve();
                if (AtenOperations.IsStorageReset(schema) && schema.WritesState)
                {
                    if (i == 0 || call.Map != null || call.Slots.Length != schema.Inputs.Length ||
                        call.Slots[^1] != current - 1 ||
                        region.Steps[i - 1].Call is not { Name: "clone", Map: null, Overload: "",
                            Arguments.Values.Length: 0, Slots: [var resetSource] } ||
                        resetSource >= region.InputCount || call.Slots.Length == 2 && call.Slots[0] != resetSource)
                        throw Unsupported();
                    foreach (int slot in call.Slots) Use(slot, current);
                    rewritten.Add(current, new(new("set", "", [resetSource], new()), current - 1, true));
                    continue;
                }
                if (AtenOperations.IsPrivateStorage(schema))
                {
                    // Expect exactly source.clone(), self.clone(), [out.clone()],
                    // set(...), result.clone(). The two target templates, if any,
                    // must be the same external input. The source cannot escape.
                    bool explicitOut = schema.Inputs[^1].Out;
                    int count = explicitOut ? 3 : 2;
                    if (call.Map != null || i < count || call.Slots.Length != count ||
                        call.Slots[0] != current - count + 1 || call.Slots[1] != current - count ||
                        explicitOut && call.Slots[2] != current - 1 || i + 1 >= region.Steps.Count ||
                        region.Steps[i + 1].Call is not { Name: "clone", Map: null, Overload: "",
                            Arguments.Values.Length: 0, Slots: [var storageResult] } || storageResult != current)
                        throw Unsupported();
                    int valueSlot = -1, targetSlot = -1;
                    for (int p = 0; p < count; ++p)
                    {
                        if (region.Steps[i - count + p].Call is not { Name: "clone", Map: null, Overload: "",
                            Arguments.Values.Length: 0, Slots: [var storageTemplate] } || storageTemplate >= region.InputCount ||
                            p > 1 && storageTemplate != targetSlot) throw Unsupported();
                        if (p == 0) valueSlot = storageTemplate;
                        else targetSlot = storageTemplate;
                    }
                    foreach (int slot in call.Slots) Use(slot, current);
                    rewritten.Add(current, new(new("copy", "", [current - 1, valueSlot], new()), current - 1,
                        false, explicitOut ? [current - 3, current - 2] : [current - 2]));
                    continue;
                }
                if (schema.Name is "_copy_from" or "_copy_from_and_resize")
                {
                    // _copy_from writes dst despite the missing alias annotation.
                    // The out overload may also write a second private destination.
                    int destinations = schema.WritesState ? 2 : 1;
                    if (call.Map != null || call.Slots.Length != destinations + 1 ||
                        schema.Name == "_copy_from_and_resize" && call.Arguments.Values.Length != 0 ||
                        call.Arguments.Values is not ([] or [AtenFlag { Name: "non_blocking", Value: false }]) ||
                        call.Slots[0] >= region.InputCount ||
                        i < destinations || i + 1 >= region.Steps.Count ||
                        region.Steps[i + 1].Call is not { Name: "clone", Map: null, Overload: "",
                            Arguments.Values.Length: 0, Slots: [var copiedFrom] } || copiedFrom != current)
                        throw Unsupported();
                    int initializedFrom = -1;
                    for (int p = 0; p < destinations; ++p)
                    {
                        if (call.Slots[p + 1] != current - destinations + p ||
                            region.Steps[i - destinations + p].Call is not { Name: "clone", Map: null, Overload: "",
                                Arguments.Values.Length: 0, Slots: [var prototype] } ||
                            prototype >= region.InputCount || p > 0 && initializedFrom != prototype)
                            throw Unsupported();
                        initializedFrom = prototype;
                    }
                    foreach (int slot in call.Slots) Use(slot, current);
                    // Resizing overwrites the entire destination, so only its dtype matters. The
                    // private clone and its shape-only prototype can be omitted from the wire.
                    if (schema.Name == "_copy_from_and_resize")
                        rewritten.Add(current, new(new("clone", "", [call.Slots[0]], new()), current - 1,
                            true, destinations == 2 ? [current - 2] : null));
                    else
                        rewritten.Add(current, new(new("copy", "", [current - 1, call.Slots[0]], new()), current - 1,
                            false, destinations == 2 ? [current - 2] : null));
                    continue;
                }
                if (schema.Name == "_add_batch_dim")
                {
                    if (call.Map != null || call.Slots is not [var tensor] || tensor >= region.InputCount ||
                        i + 1 >= region.Steps.Count || region.Steps[i + 1].Call is not
                        { Name: "_remove_batch_dim", Map: null, Slots: [var hidden] } || hidden != current)
                        throw Unsupported();
                    (privateConversions ??= []).Add(current);
                }
                if (schema.Name == "_remove_batch_dim")
                {
                    if (i == 0 || call.Map != null || call.Slots is not [var hiddenAxis] || hiddenAxis != current - 1 ||
                        region.Steps[i - 1].Call?.Name != "_add_batch_dim" || i + 1 >= region.Steps.Count ||
                        region.Steps[i + 1].Call is not { Name: "clone", Map: null, Overload: "", Slots: [var visible],
                            Arguments.Values: [AtenText { Name: "memory_format", Value: "contiguous_format" }] } ||
                        visible != current) throw Unsupported();
                    (privateConversions ??= []).Add(current);
                }
                if (schema.Name == "_pack_sequence")
                {
                    // This TorchScript operator returns the arguments themselves. Admit
                    // only present tensor arguments and independently copied projections.
                    if (call.Slots.Length != 4 || call.Map != null || call.Slots.Any(s => s >= region.InputCount))
                        throw Unsupported();
                    (packedCopies ??= []).Add(current);
                }
                if (schema is { Name: "set", Overload: "source_Tensor" } or { Name: "_efficientzerotensor", Overload: "" })
                {
                    if (call.Map != null || call.Slots.Length != schema.Inputs.Length || i + 1 == region.Steps.Count ||
                        region.Steps[i + 1].Call is not { Name: "clone", Map: null, Overload: "",
                            Slots: [var isolated], Arguments.Values.Length: 0 } || isolated != current) throw Unsupported();
                    (privateConversions ??= []).Add(current);
                }
                // ATen returns the supplied bin tensors by alias. Only independent
                // materializations of those projections can cross the FX boundary.
                if (call is { Name: "histogramdd", Overload: "TensorList_bins", Output: > 0 })
                    (packedCopies ??= []).Add(current);
                if (AtenOperations.NeedsPrivateTypedCopy(schema.Name) || AtenOperations.IsHostTransfer(schema))
                {
                    if (call.Map != null || call.Slots.Length != 1 || i + 1 == region.Steps.Count ||
                        region.Steps[i + 1].Call is not { Map: null, Overload: "", Slots: [var detachedPair] } pairCopy ||
                        detachedPair != current ||
                        (AtenOperations.ImmediateWidening(schema.Name) is { } widened
                            ? pairCopy is not { Name: "_to_copy", Arguments.Values:
                                [AtenType { Name: "dtype", Value: var requested }] } || widened != requested
                            : pairCopy is not { Name: "clone", Arguments.Values.Length: 0 })) throw Unsupported();
                    (privateConversions ??= []).Add(current);
                    if (schema.Name == "_lazy_clone")
                    {
                        // Copy-on-write also changes the source storage. The source must
                        // itself be a private clone, consumed exactly once, immediately.
                        if (i == 0 || call.Slots[0] != current - 1 ||
                            region.Steps[i - 1].Call is not { Name: "clone", Overload: "", Map: null,
                                Slots: [var original], Arguments.Values.Length: 0 } || original >= region.InputCount)
                            throw Unsupported();
                        (privatePairs ??= []).Add((current, true, true));
                    }
                }
                // PyTorch 2.10's CPU implementation clamps a contiguous argument
                // in place, despite no writable alias in its dispatcher schema.
                // Keep the mutation invisible with isolated copies on both sides.
                if (schema.Name == "_saturate_weight_to_fp16")
                {
                    if (i == 0 || i + 1 >= region.Steps.Count || call.Map != null ||
                        call.Slots is not [var owned] || owned != current - 1 ||
                        region.Steps[i - 1].Call is not { Name: "clone", Map: null, Overload: "", Slots: [var originalWeight] } ||
                        originalWeight >= region.InputCount ||
                        region.Steps[i + 1].Call is not { Name: "clone", Map: null, Overload: "", Slots: [var copiedWeight] } ||
                        copiedWeight != current) throw Unsupported();
                    (privatePairs ??= []).Add((current, true, true));
                }
                if (schema.Name == "fbgemm_pack_gemm_matrix_fp16")
                {
                    // The native pack may saturate the source weights in place.
                    // Require a private clone, then a single adjacent consumer.
                    if (i == 0 || i + 1 >= region.Steps.Count || call.Map != null ||
                        call.Slots is not [var copied] || copied != current - 1 ||
                        region.Steps[i - 1].Call is not { Name: "clone", Map: null, Overload: "",
                            Arguments.Values.Length: 0, Slots: [var baseWeights] } || baseWeights >= region.InputCount ||
                        region.Steps[i + 1].Call is not { Map: null, Slots: [_, var buffer, ..] } linear ||
                        buffer != current || !AtenOperations.IsHalfLinear(linear.Resolve())) throw Unsupported();
                    (privatePairs ??= []).Add((current, true, false));
                }
                // This JIT helper enters NoGradGuard and invokes embedding_renorm_
                // despite omitting the writable alias from its public schema.
                if (schema.Name == "_no_grad_embedding_renorm_")
                {
                    if (call.Map != null || call.Output != 0 || call.Slots is not [var ownedWeight, var rows] ||
                        ownedWeight < region.InputCount || rows >= region.InputCount ||
                        region.Steps[ownedWeight - region.InputCount].Call is not
                            { Name: "clone", Map: null, Overload: "", Slots: [var baseWeight], Arguments.Values.Length: 0 } ||
                        baseWeight >= region.InputCount) throw Unsupported();
                    Use(ownedWeight,current);
                    Use(rows,current);
                    rewritten.Add(current,new(new("embedding_renorm","",[baseWeight,rows],call.Arguments),ownedWeight,true));
                    continue;
                }
                if (schema.Name == "slice_inverse")
                {
                    // This operation reads the base sizes, strides and storage offset.
                    // A slice of exactly that base shares its storage. The surrounding
                    // slice and the restored alias must both have one private use.
                    if (i == 0 || i + 1 >= region.Steps.Count || call.Map != null ||
                        call.Slots is not [var slice, var root] || slice != current - 1 || root >= region.InputCount ||
                        region.Steps[i - 1].Call is not { Name: "slice", Overload: "Tensor", Map: null,
                            Slots: [var parent] } sliced || parent != root ||
                        !SameSettings(call.Arguments.Values, sliced.Arguments.Values) ||
                        region.Steps[i + 1].Call is not { Name: "clone", Map: null, Overload: "",
                            Arguments.Values.Length: 0, Slots: [var restored] } || restored != current)
                        throw Unsupported();
                    (privatePairs ??= []).Add((current, false, true));
                }
                if (schema.WritesState)
                {
                    if (AtenOperations.ForwardLayer(schema.Name) != null)
                    {
                        FxLayerAdjoints.ProveWrites(region,i,call,rewritten,Use);
                        i += RecurrentAdjoint.Ports-1;
                        continue;
                    }
                    if (AtenOperations.PrivateUpdateKind(schema) != null)
                    {
                        if (call.Map != null || call.Output != 0 || call.Parts != 0 ||
                            call.Slots.Length != schema.Inputs.Length || call.Slots[0] < region.InputCount ||
                            region.Steps[call.Slots[0]-region.InputCount].Call is not
                                { Name: "clone", Map: null, Overload: "", Slots: [var originalState], Arguments.Values.Length: 0 } ||
                            originalState >= region.InputCount || call.Slots.Skip(1).Any(s => s >= region.InputCount))
                            throw Unsupported();
                        foreach (int value in call.Slots) Use(value,current);
                        rewritten.Add(current,new(call with { Slots = [originalState,..call.Slots.AsSpan(1)] },call.Slots[0],true));
                        continue;
                    }
                    var pure = AtenOperations.FunctionalEquivalent(schema) ?? throw Unsupported();
                    if (schema.Name == "_mkldnn_transpose_")
                    {
                        // oneDNN has no native in-place transpose. Only lower a fresh temporary
                        // with one reader, immediately materialized back into dense storage.
                        if (call.Map != null || call.Slots is not [var blockedSlot] || i < 1 ||
                            blockedSlot != current - 1 || region.Steps[i - 1].Call is not
                            { Name: "to_mkldnn", Overload: "", Map: null } ||
                            i + 1 >= region.Steps.Count || region.Steps[i + 1].Call is not
                            { Name: "to_dense", Overload: "", Map: null, Slots: [var denseValue] } ||
                            denseValue != current || pure.Name != "_mkldnn_transpose") throw Unsupported();
                        Use(blockedSlot, current);
                        rewritten.Add(current, new(call with { Name = pure.Name }, blockedSlot, false));
                        continue;
                    }
                    if (schema is { Name: "multinomial", Overload: "out" })
                    {
                        if (call.Map != null || call.Slots is not [var probs,var sampleStorage] || sampleStorage < region.InputCount ||
                            probs >= region.InputCount || region.Steps[sampleStorage-region.InputCount].Call is not
                                { Name: "new_zeros", Overload: "", Map: null, Slots: [var template] } || template != probs)
                            throw Unsupported();
                        Use(probs,current);
                        Use(sampleStorage,current);
                        rewritten.Add(current,new(new(pure.Name,pure.Overload,[probs],call.Arguments), sampleStorage,true));
                        continue;
                    }
                    if (AtenOperations.IsRandomActivation(schema.Name))
                    {
                        if (call.Slots.Length != schema.Inputs.Length || call.Map != null || call.Output != 0)
                            throw Unsupported();
                        // The mutable noise tensor must be fresh and never read
                        // again. The functional overload exposes noise explicitly.
                        int Cloned(int slot)
                        {
                            if (slot < region.InputCount || region.Steps[slot - region.InputCount].Call is not
                                { Name: "clone", Overload: "", Map: null, Slots: [var baseSlot], Arguments.Values.Length: 0 } ||
                                baseSlot >= region.InputCount) throw Unsupported();
                            return baseSlot;
                        }
                        int input = call.Slots[0], noise = call.Slots[1];
                        int destination = schema.Overload == "out" ? call.Slots[2] :
                            schema.Name == "rrelu_with_noise_" ? input : -1;
                        int x = destination == input ? Cloned(input) : input;
                        if (x >= region.InputCount || destination >= 0 && Cloned(destination) != x ||
                            call.Slots.Distinct().Count() != call.Slots.Length) throw Unsupported();
                        int originalNoise = Cloned(noise);
                        foreach (int slot in call.Slots) Use(slot,current);
                        rewritten.Add(current, new(new(pure.Name,"",[x,originalNoise],call.Arguments),
                            destination,destination >= 0,[noise]));
                        continue;
                    }
                    if (AtenOperations.IsBatchWrapper(schema) || AtenOperations.IsLayerWrapper(schema.Name))
                    {
                        RewriteWithReserve(region, i, call, pure, rewritten, Use);
                        i += schema.Outputs.Length - 1;
                        continue;
                    }
                    if (AtenOperations.IsOptimizer(schema) || AtenOperations.IsScaling(schema))
                    {
                        int statePorts = AtenOperations.IsScaling(schema) ? AtenOperations.ScalePorts(schema, call.Slots.Length) :
                            pure.Outputs.Length;
                        RewriteOptimizer(region, i, call, pure, statePorts, rewritten, Use);
                        i += statePorts - 1;
                        continue;
                    }
                    if (AtenOperations.IsShapeWrite(schema))
                    {
                        bool ownsStorage = schema is { Name: "set_", Overload: "source_Tensor_storage_offset" };
                        // A transpose can preserve non-contiguous strides in an ordinary clone.
                        // Require an explicit dense copy before returning its result.
                        if (i == 0 || i + 1 >= region.Steps.Count || call.Map != null ||
                            call.Slots.Length != schema.Inputs.Length || call.Slots[0] != current - 1 ||
                            region.Steps[i - 1].Call is not { Name: "clone", Overload: "", Map: null,
                                Arguments.Values.Length: 0, Slots: [var originalShape] } ||
                            originalShape >= region.InputCount ||
                            !ownsStorage && call.Slots.Length == 2 && call.Slots[1] >= region.InputCount ||
                            region.Steps[i + 1].Call is not { Name: "clone", Overload: "", Map: null,
                                Slots: [var resultOfView] } final || resultOfView != current ||
                            final.Arguments.Values is not [AtenText { Name: "memory_format", Value: "contiguous_format" }] &&
                            (final.Arguments.Values.Length != 0 || AtenOperations.Kind(schema) == OperationKind.Transpose))
                            throw Unsupported();
                        Use(current - 1, current);
                        if (schema.Name == "fill_diagonal_")
                        {
                            // The sole clone becomes the short vector of diagonal values.
                            // diagonal_scatter reads the original matrix without writing it.
                            Use(originalShape, current);
                            rewritten.Add(current, new(new(pure.Name, pure.Overload, [originalShape, current - 1],
                                new()), current - 1, false));
                            continue;
                        }
                        int[] direct = [originalShape, .. call.Slots.AsSpan(1)];
                        if (ownsStorage)
                        {
                            if (i < 2 || direct[1] != current - 2 ||
                                region.Steps[i - 2].Call is not { Name: "clone", Overload: "", Map: null,
                                    Slots: [var originalStorage], Arguments.Values.Length: 0 } ||
                                originalStorage >= region.InputCount) throw Unsupported();
                            Use(current - 2, current);
                            direct[1] = originalStorage;
                        }
                        foreach (int slot in direct) Use(slot, current);
                        rewritten.Add(current, new(new(pure.Name, pure.Overload, direct,
                            AtenOperations.ShapeWriteArguments(schema, call.Arguments)), current - 1, true,
                            ownsStorage ? [current - 2] : null));
                        continue;
                    }
                    if (AtenOperations.IsInitializer(schema))
                        call = call with { Arguments = AtenOperations.InitializerArguments(schema, call.Arguments) };
                    if (pure is { Name: "bernoulli", Overload: "p" } &&
                        call.Arguments.Values.All(a => a.Name != "p"))
                        call = call with { Arguments = new([.. call.Arguments.Values, new AtenNumber("p", .5)]) };
                    if (AtenOperations.IsDenseAllocation(schema))
                    {
                        // The out allocation may only reuse a private clone.
                        // Both storage producers must die at their single use.
                        if (i == 0 || call.Map != null || call.Slots.Length != pure.Inputs.Length + 1 ||
                            call.Slots[^1] != current - 1 || region.Steps[i - 1].Call is not
                            { Name: "clone", Overload: "", Map: null, Slots: [var baseStorage],
                                Arguments.Values.Length: 0 } || baseStorage >= region.InputCount)
                            throw Unsupported();
                        foreach (int slot in call.Slots) Use(slot, current);
                        fresh[current] = true;
                        (privatePairs ??= []).Add((current, true, false));
                        continue;
                    }
                    if (schema is { Name: "clone", Overload: "out" } && call.Slots is [var inputCopy, var storage] &&
                        storage == current - 1 && i > 0 && region.Steps[i - 1].Call is { Map: null } allocated &&
                        (allocated is { Name: "_make_dep_token", Overload: "", Slots.Length: 0 } ||
                            AtenOperations.IsDenseAllocation(allocated.Resolve())))
                    {
                        if (inputCopy >= region.InputCount || call.Map != null || call.Arguments.Values.Length != 0)
                            throw Unsupported();
                        Use(inputCopy, current);
                        Use(storage, current);
                        rewritten.Add(current, new(call with { Overload = "", Slots = [inputCopy] }, storage, true));
                        continue;
                    }
                    if (AtenOperations.IsBlockedLayout(schema.Name) && schema.Outputs.Length == 1)
                    {
                        // Only a freshly converted buffer may be written. Its
                        // exact shape is checked against the computed result.
                        int layoutDestination = call.Slots[^1];
                        if (i == 0 || call.Map != null || schema.Overload != "out" || layoutDestination != current - 1 ||
                            region.Steps[i - 1].Call is not { Name: "to_mkldnn", Overload: "", Map: null })
                            throw Unsupported();
                        foreach (var port in call.Slots) Use(port, current);
                        rewritten.Add(current, new(call with { Overload = "", Slots = call.Slots[..^1] }, layoutDestination, true));
                        continue;
                    }
                    if (AtenOperations.IsPrivateObserver(schema))
                    {
                        RewriteObserver(region, i, call, pure, rewritten, Use);
                        i += schema.Outputs.Length - 1;
                        continue;
                    }
                    if (AtenOperations.IsQuantizedAllocation(schema))
                    {
                        // Only the exact chain quantize -> empty.out ->
                        // quantize.out -> clone may discard a second destination.
                        // The producer and writer use the same typed arguments.
                        if (i == 0 || i + 1 >= region.Steps.Count || call.Map != null ||
                            call.Slots.Length != pure.Inputs.Length + 1 || call.Slots[^1] != current - 1 ||
                            region.Steps[i - 1].Call is not { Map: null, Overload: "",
                                Name: "quantize_per_tensor" or "quantize_per_channel" } creator ||
                            region.Steps[i + 1].Call is not { Map: null, Overload: "out" } writer ||
                            creator.Name != writer.Name || writer.Slots.Length != creator.Slots.Length + 1 ||
                            writer.Slots[^1] != current || !creator.Slots.AsSpan().SequenceEqual(writer.Slots.AsSpan()[..^1]) ||
                            !SameSettings(creator.Arguments.Values, writer.Arguments.Values)) throw Unsupported();
                        foreach (int slot in call.Slots) Use(slot, current);
                        fresh[current] = true;
                        (privatePairs ??= []).Add((current, true, false));
                        continue;
                    }
                    if (AtenOperations.IsCooDestination(schema))
                    {
                        // Only the fresh empty COO factory owns its storage.
                        // Building from indices and values can alias those inputs.
                        int destination = current - 1;
                        if (i == 0 || call.Map != null || call.Slots.Length != pure.Inputs.Length + 1 ||
                            call.Slots[^1] != destination || call.Slots[..^1].Any(slot => slot >= region.InputCount) ||
                            region.Steps[i - 1].Call is not { Name: "sparse_coo_tensor", Overload: "size", Map: null,
                                Slots.Length: 0 } allocation || i + 1 >= region.Steps.Count ||
                            region.Steps[i + 1].Call is not { Name: "to_dense", Overload: "", Map: null,
                                Slots: [var projected] } || projected != current ||
                            allocation.Arguments.Values.OfType<AtenIntegers>().SingleOrDefault(a => a.Name == "size")
                                is not { } targetSize ||
                            call.Arguments.Values.OfType<AtenIntegers>().SingleOrDefault(a => a.Name == "size")
                                is not { } requestedSize || !targetSize.Values.AsSpan().SequenceEqual(requestedSize.Values))
                            throw Unsupported();
                        foreach (int slot in call.Slots) Use(slot, current);
                        rewritten.Add(current, new(call with { Overload = pure.Overload, Slots = call.Slots[..^1] },
                            destination, true));
                        continue;
                    }
                    if (AtenOperations.IsSparseMutation(schema))
                    {
                        // A fresh COO conversion of an external dense operand owns
                        // both components. A tensor assembled from supplied indices
                        // or values cannot be a private in-place destination.
                        int arity = AtenOperations.SparseInputs(schema);
                        if (call.Map != null || call.Slots.Length != arity ||
                            call.Slots[0] != current - arity || call.Slots[^1] != current - 1 ||
                            i < arity || i + 1 >= region.Steps.Count ||
                            region.Steps[i + 1].Call is not { Name: "to_dense", Overload: "", Map: null,
                                Slots: [var projected] } || projected != current) throw Unsupported();
                        foreach (int slot in call.Slots)
                        {
                            if (region.Steps[slot - region.InputCount].Call is not { Name: "_to_sparse", Overload: "",
                                Slots: [var original], Map: null, Arguments.Values.Length: 0 } ||
                                original >= region.InputCount) throw Unsupported();
                            Use(slot, current);
                        }
                        rewritten.Add(current, new(call with { Name = pure.Name }, call.Slots[0], false));
                        continue;
                    }
                    if (pure.Name == "_histogramdd_bin_edges" ||
                        AtenOperations.IsAffineList(pure) || AtenOperations.IsQuantizedTensor(pure) ||
                        AtenOperations.OwnsSparseResult(pure) || AtenOperations.OwnsBatchResult(pure))
                    {
                        // Sparse and quantized destinations retain layout or metadata. Erase
                        // only an allocation produced by the same pure computation, with
                        // identical operands and scalar settings, or a fresh metadata vector.
                        int targetSlot = call.Slots[^1];
                        int[] arguments = call.Slots[..^1];
                        if (targetSlot < region.InputCount || call.Map != null ||
                            region.Steps[targetSlot - region.InputCount].Call is not { Map: null } seed ||
                            arguments.Contains(targetSlot)) throw Unsupported();
                        if (AtenOperations.IsQuantizedAllocation(seed.Resolve()))
                        {
                            if (pure.Name is not ("quantize_per_channel" or "quantize_per_tensor") ||
                                pure.Overload != "" || targetSlot != current - 1 || arguments.Any(id => id >= targetSlot))
                                throw Unsupported();
                        }
                        else if (pure.Name is "q_per_channel_scales" or "q_per_channel_zero_points")
                        {
                            if (seed is not { Name: "new_zeros", Overload: "", Slots: [var parent] } ||
                                arguments.Length != 1 || parent != arguments[0]) throw Unsupported();
                        }
                        else if (!ReferenceEquals(seed.Resolve(), pure) || seed.Output != call.Output ||
                            seed.Parts != call.Parts || !arguments.AsSpan().SequenceEqual(seed.Slots) ||
                            !SameSettings(call.Arguments.Values, seed.Arguments.Values)) throw Unsupported();
                        if (call.Parts > 0)
                        {
                            int first = i - call.Output;
                            if (first < 0 || first > region.Steps.Count - call.Parts) throw Unsupported();
                            if (call.Output == 0)
                                for (int port = 1; port < call.Parts; ++port)
                                {
                                    if (region.Steps[first + port].Call is not { Map: null } next ||
                                        next.Name != call.Name || next.Overload != call.Overload || next.Output != port ||
                                        next.Parts != call.Parts || next.Slots.Length != call.Slots.Length ||
                                        !next.Slots.AsSpan(0, arguments.Length).SequenceEqual(arguments) ||
                                        !SameSettings(next.Arguments.Values, call.Arguments.Values)) throw Unsupported();
                                }
                            else if (region.Steps[first].Call is not { Output: 0 } leader ||
                                leader.Name != call.Name || leader.Overload != call.Overload || leader.Parts != call.Parts)
                                throw Unsupported();
                        }
                        foreach (int slot in call.Slots) Use(slot, current);
                        rewritten.Add(current, new(call with { Overload = pure.Overload, Slots = arguments }, targetSlot, true));
                        continue;
                    }
                    if (schema.Outputs.Length > 1 || AtenOperations.IsScanHelper(schema))
                    {
                        RewriteTuple(region, i, call, pure, rewritten, Use);
                        i += pure.Outputs.Length - 1;
                        continue;
                    }
                    int[] operands = call.Slots;
                    if (pure.Name is "fft_fftfreq" or "fft_rfftfreq" ||
                        pure.Inputs.Length == 0 && (AtenOperations.IsPrivateFactory(pure) || AtenOperations.IsSample(pure)))
                    {
                        if (operands is not [var allocation] || allocation < region.InputCount ||
                            region.Steps[allocation - region.InputCount].Call is not
                                { Name: "zeros", Overload: "", Slots.Length: 0, Map: null }) throw Unsupported();
                        Use(allocation, current);
                        rewritten.Add(current, new(new(pure.Name, pure.Overload, [], call.Arguments), allocation, true));
                        continue;
                    }
                    int target = operands[0];
                    bool erase = false;
                    if (schema.Inputs[^1].Out || AtenOperations.IsHalfLinear(schema))
                    {
                        // FX omits None tensor arguments. Only the exact nullable
                        // suffixes below can be absent before the destination.
                        var operation = AtenOperations.Kind(pure);
                        bool withoutWeights = operation == OperationKind.BinaryLogitsLoss && operands.Length == 3 &&
                            schema.Inputs is [_, _, { Name: "weight", Nullable: true },
                                { Name: "pos_weight", Nullable: true }, { Out: true }];
                        withoutWeights |= operation is OperationKind.BinaryProbabilityLoss or OperationKind.BinaryProbabilityGradient or
                            OperationKind.MarginObjective or OperationKind.MarginGradient &&
                            schema.Inputs is [.., { Name: "weight", Nullable: true }, { Out: true }] &&
                            operands.Length == schema.Inputs.Length - 1;
                        withoutWeights |= operation is OperationKind.Histogram or OperationKind.BinCount &&
                            schema.Inputs is [.., { Name: "weight" or "weights", Nullable: true }, { Out: true }] &&
                            operands.Length == schema.Inputs.Length - 1;
                        bool withoutBias = AtenOperations.IsHalfLinear(schema) && operands.Length == 3 && schema.Inputs[2].Nullable ||
                            operation is OperationKind.Conv or OperationKind.ConvTranspose && operands.Length == 3 &&
                            schema.Inputs is [_, _, { Name: "bias", Nullable: true }, { Out: true }];
                        withoutBias |= operation == OperationKind.CombinedConvolution &&
                            schema.Inputs is [.., { Name: "bias", Nullable: true }, { Out: true }] &&
                            operands.Length == schema.Inputs.Length - 1;
                        bool withoutSorter = operation == OperationKind.SearchSorted &&
                            schema.Inputs is [.., { Name: "sorter", Nullable: true }, { Out: true }] &&
                            operands.Length == schema.Inputs.Length - 1;
                        bool withoutBagWeights = operation == OperationKind.EmbeddingBagGradient &&
                            schema.Name == "_embedding_bag_dense_backward" && operands.Length == 6 &&
                            schema.Inputs is [_, _, _, _, _, { Name: "per_sample_weights", Nullable: true }, { Out: true }];
                        bool withoutMask = operation == OperationKind.TransformerEncoderLayer && operands.Length == 14 &&
                            schema.Inputs is [.., { Name: "mask", Nullable: true }, { Out: true }];
                    withoutMask |= schema.Name == "_triton_multi_head_attention" && operands.Length == 8 &&
                        schema.Inputs is [.., { Name: "mask", Nullable: true }, { Out: true }];
                        bool withoutEndpoints = operation == OperationKind.Difference && operands.Length == 2 &&
                            schema.Inputs is [_, { Name: "prepend", Nullable: true },
                                { Name: "append", Nullable: true }, { Out: true }];
                        // Assembly operations bind one tensor list as a variable number of FX slots.
                        bool sequence = operation is OperationKind.Concat or OperationKind.Stack or
                            OperationKind.MultiDot or OperationKind.BlockDiagonal or OperationKind.ChunkConcat &&
                            schema.Inputs is [{ List: true }, { Out: true }];
                        sequence |= pure.Name == "_histogramdd_from_bin_tensors" && operands.Length is >= 3 and <= 10;
                        sequence |= pure.Name is "_scaled_mm" or "_scaled_mm_v2" && operands.Length == 5;
                        bool segments = operation == OperationKind.SegmentReduction && operands.Length == 3 ||
                                        operation == OperationKind.SegmentGradient && operands.Length == 5;
                        sequence |= AtenOperations.IsCoordinateList(pure) &&
                            operands.Length - schema.Inputs.Length is >= 0 and < 8;
                        if (AtenOperations.IsCoordinateList(pure) && operands.AsSpan(0, operands.Length - 1).Contains(operands[^1]))
                            throw Unsupported();
                        int expected = schema.Inputs.Length +
                            (call.MapSource is { } map && AtenOperations.HasScaleVector(map) ? 1 : 0);
                        if (operands.Length < 2 || !withoutBias && !withoutMask && !withoutWeights && !withoutSorter &&
                            !withoutBagWeights && !withoutEndpoints && !sequence && !segments && operands.Length != expected)
                            throw Unsupported();
                        int destination = operands[^1];
                        target = destination;
                        operands = operands[..^1];
                        // Products and convolutions can still need values under an earlier write.
                        // Their out variants require independent storage even if the shape coincides.
                        if (destination == operands[0] &&
                            operation is OperationKind.MatMul or OperationKind.Gemm or
                                >= OperationKind.OuterProduct and <= OperationKind.AddBatchSum or
                                OperationKind.Conv or OperationKind.ConvTranspose or OperationKind.OrthogonalPolynomial or
                                OperationKind.TransformerEncoderLayer)
                            throw Unsupported();
                        // The actual row count is known only after selection. A subsequent
                        // contiguous clone is the sole observable value, never the resized buffer.
                        bool terminal = operation is OperationKind.NonZero or OperationKind.Compress;
                        if (terminal && (destination != current - 1 || i == 0 || call.Map != null ||
                            operands.Any(s => s >= region.InputCount) || region.Steps[i - 1].Call is not
                                { Name: "new_zeros", Overload: "", Slots.Length: 1, Map: null }))
                            throw Unsupported();
                        bool matrix = terminal || operation is OperationKind.LinearAlgebra or OperationKind.Fourier ||
                            pure.Name == "_trilinear" || AtenOperations.IsAffineSimulation(pure);
                        bool series = segments || pure.Name is "batch_norm_elemt" or "batch_norm_backward_elemt" ||
                            operation is OperationKind.BitCast or OperationKind.RandomSample ||
                            pure.Name is "msort" or "conv_tbc" or "repeat_interleave" or "fractional_max_pool2d_backward" or
                            "fractional_max_pool3d_backward" || operation is OperationKind.Histogram or
                            OperationKind.BinCount or OperationKind.MarginObjective or OperationKind.MarginGradient or
                            OperationKind.BinaryProbabilityLoss or OperationKind.CtcGradient or
                            OperationKind.BinaryProbabilityGradient or OperationKind.Difference or OperationKind.CountNonZero or
                            OperationKind.NonZeroStatic or OperationKind.TakeFlat or OperationKind.LinearSpace or OperationKind.LogSpace;
                        series |= pure.Name is "resize" or "resize_as" or "_resize_output" || AtenOperations.IsSpatialKernel(pure);
                        bool dedicated = call.Map == null && (matrix || series ||
                            pure.Name == "_triton_multi_head_attention" || AtenOperations.NeedsDedicatedOutput(schema) ||
                            AtenOperations.IsPartition(schema));
                        if (IsReduction(operation) || dedicated)
                        {
                            // Copy and reduction outputs can change rank or dtype. Prove that
                            // the destination is a private allocation from the same operands.
                            // Binding still verifies all attributes, shapes and element types.
                            // A mapped reduction must overwrite a separate private scalar
                            // per list element. The map identity is checked before rewriting.
                            if (destination < region.InputCount ||
                                call.Map != null && call.MapSource?.Name is not ("_foreach_max" or "_foreach_norm") ||
                                region.Steps[destination - region.InputCount].Call is not
                                    { Map: null } previous ||
                                previous.Resolve() is not { WritesState: false } prior)
                                throw Unsupported();
                            if (dedicated)
                            {
                                // Do not erase a view or discard any input used only to size
                                // the destination. The remaining graph must stay connected.
                                bool scalarIndex = operation == OperationKind.SearchSorted &&
                                    schema.Overload == "Scalar_out" && prior is { Name: "argmax", Overload: "" } &&
                                    previous.Arguments.Values.Length == 0;
                                bool matrixStorage = matrix && previous is { Name: "new_zeros", Overload: "", Slots.Length: 1 };
                                // The dense values used to construct the sole sparse operand
                                // also provide a dense allocation anchor for its scalar or dense result.
                                bool sparseValues = matrixStorage && pure.Name is "_to_dense" or "_sparse_sum" or "native_norm" &&
                                    operands is [var sparse] && sparse >= region.InputCount &&
                                    region.Steps[sparse - region.InputCount].Call is { Name: "sparse_coo_tensor",
                                        Map: null, Slots: [_, var values] } && previous.Slots[0] == values;
                                bool sequenceValues = matrixStorage && AtenOperations.IsBatchProjection(pure) &&
                                    operands is [var nested] && nested >= region.InputCount &&
                                    region.Steps[nested - region.InputCount].Call is { Name: "_nested_from_padded",
                                        Map: null, Slots: [var padded, _] } && previous.Slots[0] == padded;
                                sequenceValues |= matrixStorage && pure.Name == "_nested_get_values_copy" &&
                                    operands is [var jagged] && jagged >= region.InputCount &&
                                    region.Steps[jagged - region.InputCount].Call is { Name: "_nested_view_from_jagged",
                                        Map: null, Slots: [var originalValues, _, _] } && previous.Slots[0] == originalValues;
                                sparseValues |= matrixStorage && AtenOperations.IsStoredComponent(pure) &&
                                    operands is [var privateMatrix] && privateMatrix >= region.InputCount &&
                                    region.Steps[privateMatrix - region.InputCount].Call is
                                        { Name: "sparse_coo_tensor" or "sparse_csr_tensor" or "sparse_csc_tensor",
                                            Map: null, Slots.Length: 2 or 3 } sourceMatrix &&
                                    previous.Slots[0] == sourceMatrix.Slots[^1];
                                bool seriesStorage = series && previous is { Name: "new_zeros", Overload: "", Slots.Length: 1 } &&
                                    previous.Arguments.Values.All(a => a.Name is "size" or "dtype");
                                if (!matrixStorage && !seriesStorage && !scalarIndex && !AtenOperations.CanEraseAllocation(prior) ||
                                    !sparseValues && !sequenceValues && previous.Slots.Any(i => !operands.Contains(i))) throw Unsupported();
                            }
                            else if (operands.Length != 1 || previous.Slots is not [var input] ||
                                input != operands[0] || !IsReduction(AtenOperations.Kind(prior)))
                                throw Unsupported();
                            Use(destination, current);
                            erase = true;
                        }
                        // Same-type writes can consume the private clone instead of its
                        // source. This preserves the dependency and avoids an orphan buffer.
                        else if (destination != operands[0])
                        {
                            if (destination < region.InputCount ||
                                region.Steps[destination - region.InputCount].Call is not
                                    { Name: "clone", Overload: "", Slots: [var original] } ||
                                original != operands[0]) throw Unsupported();
                            Use(original, current);
                            operands[0] = destination;
                        }
                    }
                    foreach (int slot in operands) Use(slot, current);
                    rewritten.Add(current, new(call with { Name = pure.Name, Overload = pure.Overload, Slots = operands, Map = null }, target, erase));
                }
                else
                {
                    foreach (int slot in call.Slots) Use(slot, current);
                    fresh[current] = !AtenOperations.MayAliasInput(schema) &&
                        (schema.Name is "clone" or "to_mkldnn" || AtenOperations.Kind(schema) != OperationKind.Identity);
                }
            }
            else
            {
                Use(step.Input, current);
                if (step.Other is int other) Use(other, current);
                fresh[current] = step.Op != FxOp.Transpose2D;
            }
        }
        if (packedCopies != null)
            foreach (int slot in packedCopies)
            {
                int sinkIndex = singleConsumer[slot];
                if (sinkIndex <= slot || !fresh[sinkIndex] ||
                    region.Steps[sinkIndex - region.InputCount].Call is not
                        { Name: "clone", Overload: "", Map: null, Slots: [var originalSlot], Arguments.Values.Length: 0 } ||
                    originalSlot != slot) throw Unsupported();
            }
        if (privateConversions != null)
            foreach (int slot in privateConversions)
                if (singleConsumer[slot] != slot + 1 || !fresh[slot + 1]) throw Unsupported();
        if (privatePairs != null)
            foreach (var (slot, before, after) in privatePairs)
                if (before && !fresh[slot - 1] || after && !fresh[slot + 1] || singleConsumer[slot - 1] != slot ||
                    singleConsumer[slot] != slot + 1) throw Unsupported();
        foreach (var (written, replacement) in rewritten)
        {
            int target = replacement.Destination;
            int consumer = singleConsumer[written];
            // Both the original and the mutated value must die in this graph. No input, alias,
            // additional read, exported version counter or chained mutation can observe the write.
            if (replacement.PrivateState is { } state)
                foreach (int slot in state)
                    if (!fresh[slot] || singleConsumer[slot] != written) throw Unsupported();
            if (region.Steps[written - region.InputCount].Call is { } batch &&
                AtenOperations.PrivateReserve(batch.Resolve(),batch.Output))
            {
                if (consumer != 0 || target >= 0 && (!fresh[target] || singleConsumer[target] != written))
                    throw Unsupported();
                continue;
            }
            if (target >= 0 && (!fresh[target] || singleConsumer[target] != written) ||
                consumer <= written || !fresh[consumer])
                throw Unsupported();
            if (replacement.EraseOriginal)
            {
                var sink = region.Steps[consumer - region.InputCount].Call;
                if (Terminal(replacement))
                {
                    int ports = replacement.Call.Resolve().Outputs.Length;
                    if (consumer != written + ports || consumer != size - ports + replacement.Call.Output ||
                        region.Outputs.Count != ports || region.Outputs[replacement.Call.Output] != consumer ||
                        sink is not
                        {
                            Name: "clone", Overload: "", Slots: [var selected], Map: null,
                            Arguments.Values: [AtenText { Name: "memory_format", Value: "contiguous_format" }]
                        } || selected != written) throw Unsupported();
                }
                else if (AtenOperations.IsBlockedLayout(replacement.Call.Name) &&
                    AtenOperations.BlockedResult(replacement.Call.Name, replacement.Call.Output))
                {
                    if (consumer != written + replacement.Call.Resolve().Outputs.Length || sink is not
                        { Name: "to_dense", Overload: "", Map: null, Slots: [var denseSource] } ||
                        denseSource != written) throw Unsupported();
                }
                else if (AtenOperations.OwnsBatchResult(replacement.Call.Resolve()))
                {
                    string projection = replacement.Call.Name == "_nested_view_from_jagged_copy"
                        ? "_nested_get_values_copy" : "nested_to_padded_tensor";
                    if (sink is not { Overload: "", Map: null, Slots: [var packed] } || sink.Name != projection ||
                        consumer != written + 1 || packed != written || target != written - 1) throw Unsupported();
                }
                else if (AtenOperations.OwnsSparseResult(replacement.Call.Resolve()) ||
                    region.Steps[written - region.InputCount].Call is { } source &&
                    AtenOperations.IsCooDestination(source.Resolve()))
                {
                    if (sink is not { Name: "to_dense", Overload: "", Map: null, Slots: [var projected] } ||
                        consumer != written + 1 || projected != written || target != written - 1) throw Unsupported();
                }
                else if (sink is not { Name: "clone", Overload: "", Map: null, Slots.Length: 1 }) throw Unsupported();
            }
        }
        return rewritten;

        void Use(int slot, int consumer) => singleConsumer[slot] = singleConsumer[slot] == 0 ? consumer : -1;
    }

    // Stateful normalization may mutate running statistics only in two
    // independent clones with no subsequent reader. Materialized statistics
    // belong to the separate, explicit functional overload.
    private static void RewriteWithReserve(FxRegion region, int first, FxAtenCall call, LibrarySchema pure,
        Dictionary<int, Replacement> rewritten, Action<int, int> use)
    {
        int leader = region.InputCount + first;
        int ports = call.Resolve().Outputs.Length;
        bool update = call.Name is "_native_batch_norm_legit" or "_batch_norm_with_update";
        bool writes = call.Overload == "out";
        int operands = call.Slots.Length - (writes ? ports : 0);
        if (operands < 3 || call.Output != 0 || call.Map != null || first > region.Steps.Count - ports ||
            update && (operands != 5 || call.Slots[3] == call.Slots[4])) throw Unsupported();
        int[] reads = call.Slots[..operands];
        var attributes = call.Name == "_batch_norm_with_update" ?
            new AtenArguments([.. call.Arguments.Values, new AtenFlag("training", true)]) : call.Arguments;
        if (update)
            for (int i = 3; i <= 4; ++i)
                if (reads[i] < region.InputCount || reads.AsSpan(0, 3).Contains(reads[i]) ||
                    region.Steps[reads[i] - region.InputCount].Call is not
                        { Name: "clone", Overload: "", Map: null, Arguments.Values.Length: 0, Slots.Length: 1 })
                    throw Unsupported();
        int[]? state = update ? [reads[3], reads[4]] : null;
        if (state != null)
            for (int i = 3; i <= 4; ++i)
                reads[i] = region.Steps[reads[i] - region.InputCount].Call!.Slots[0];
        foreach (int slot in call.Slots[..operands]) use(slot, leader);
        for (int i = 0; i < ports; ++i)
        {
            int current = leader + i;
            var step = region.Steps[first + i];
            step.Validate(current);
            if (step.Call is not { Map: null } sibling || sibling.Name != call.Name ||
                sibling.Overload != call.Overload || sibling.Output != i ||
                !sibling.Slots.SequenceEqual(call.Slots) ||
                !SameSettings(call.Arguments.Values, sibling.Arguments.Values)) throw Unsupported();
            int target = writes ? call.Slots[operands + i] : -1;
            if (writes)
            {
                if (target < region.InputCount || target >= leader || reads.Contains(target) ||
                    region.Steps[target - region.InputCount].Call is not
                        { Name: "new_zeros" or "clone", Overload: "", Map: null, Slots.Length: 1 })
                    throw Unsupported();
                use(target, current);
            }
            rewritten.Add(current, new(new(pure.Name, pure.Overload, reads, attributes) { Output = i },
                target, writes, i == 0 ? state : null));
        }
    }

    // Reconstruct private versions of all mutable lists together, including
    // state not returned by the source operator. No partial mutations escape.
    private static void RewriteOptimizer(FxRegion region, int first, FxAtenCall call, LibrarySchema pure, int ports,
        Dictionary<int, Replacement> rewritten, Action<int, int> use)
    {
        if (first > region.Steps.Count - ports || call.Output != 0 || call.Map != null) throw Unsupported();
        int outputs = !call.Resolve().Inputs[^1].Out ? 0 : AtenOperations.IsScaleList(pure) ? ports - 1 : 1;
        int leader = region.InputCount + first;
        int[] operands = call.Slots[..^outputs];
        int[] targets = new int[ports];
        for (int i = 0; i < ports; ++i)
        {
            int slot = i < outputs ? call.Slots[operands.Length + i] : call.Slots[i];
            if (slot < region.InputCount || slot >= leader || region.Steps[slot - region.InputCount].Call is not
                { Name: "clone", Overload: "", Map: null, Slots: [var original], Arguments.Values.Length: 0 } ||
                original >= region.InputCount || i < outputs && original != operands[i]) throw Unsupported();
            operands[i] = original;
            targets[i] = slot;
        }
        for (int i = 0; i < ports; ++i)
        {
            var step = region.Steps[first + i];
            step.Validate(leader + i);
            if (step.Call is not { Map: null } sibling || sibling.Name != call.Name ||
                sibling.Overload != call.Overload || sibling.Output != i || !sibling.Slots.SequenceEqual(call.Slots) ||
                !SameSettings(call.Arguments.Values, sibling.Arguments.Values)) throw Unsupported();
            use(targets[i], leader + i);
            foreach (int slot in operands) use(slot, leader + i);
            // PyTorch out overloads copy only the explicit destinations. The other
            // private clones still contain the original optimizer or AMP state.
            FxAtenCall projected = outputs > 0 && i >= outputs
                ? new("clone", "", [operands[i]], new())
                : new(pure.Name, pure.Overload, operands, call.Arguments) { Output = i };
            rewritten.Add(leader + i, new(projected, targets[i], true));
        }
    }

    // All four observer statistics must be distinct private clones of inputs.
    // Every projected result must be copied, including optional out buffers.
    private static void RewriteObserver(FxRegion region, int first, FxAtenCall call, LibrarySchema pure,
        Dictionary<int, Replacement> rewritten, Action<int, int> use)
    {
        int ports = call.Resolve().Outputs.Length;
        bool output = call.Overload == "out";
        if (call.Slots.Length != (output ? 9 : 7) || first > region.Steps.Count - ports ||
            call.Output != 0 || call.Map != null) throw Unsupported();
        int leader = region.InputCount + first;
        int[] operands = call.Slots[..7];
        int[] state = operands[3..];
        for (int i = 3; i < operands.Length; ++i)
        {
            int slot = operands[i];
            if (slot < region.InputCount || region.Steps[slot - region.InputCount].Call is not
                { Name: "clone", Overload: "", Map: null, Slots: [var original], Arguments.Values.Length: 0 } ||
                original >= region.InputCount) throw Unsupported();
            use(slot, leader);
            operands[i] = original;
        }
        for (int i = 0; i < ports; ++i)
        {
            var step = region.Steps[first + i];
            step.Validate(leader + i);
            if (step.Call is not { Map: null } sibling || sibling.Name != call.Name ||
                sibling.Overload != call.Overload || sibling.Output != i ||
                !sibling.Slots.AsSpan().SequenceEqual(call.Slots) ||
                !SameSettings(call.Arguments.Values, sibling.Arguments.Values)) throw Unsupported();
            int destination = -1;
            if (output)
            {
                destination = call.Slots[7 + i];
                if (destination < region.InputCount || region.Steps[destination - region.InputCount].Call is not
                    { Name: "new_zeros", Overload: "", Map: null, Slots: [var source] } || source != operands[0])
                    throw Unsupported();
                use(destination, leader + i);
            }
            for (int index = 0; index < 3; ++index) use(operands[index], leader + i);
            rewritten.Add(leader + i, new(new(pure.Name, pure.Overload, operands, call.Arguments)
                { Output = i }, destination, true, i == 0 ? state : null));
        }
    }

    internal static bool Terminal(Replacement? write) => write is { EraseOriginal: true } &&
        AtenOperations.Kind(write.Call.Resolve()) is OperationKind.NonZero or OperationKind.Compress or OperationKind.Unique;

    // A logical call is represented by adjacent ordered projections. Validate
    // the entire group before removing any allocation. Each destination has
    // one write and must be copied into an independent result, as checked by Prove.
    private static void RewriteTuple(FxRegion region, int first, FxAtenCall call, LibrarySchema pure,
        Dictionary<int, Replacement> rewritten, Action<int, int> use)
    {
        var attributes = call.Arguments;
        if (call is { Name: "_slow_conv2d_backward", Overload: "grad_input" })
        {
            // This overload always requests all three gradients. Never let a caller
            // supply a hidden mask on the destination-only signature.
            attributes.Validate(call.Resolve());
            attributes = new([.. attributes.Values, new AtenIntegers("output_mask", [1, 1, 1])]);
        }
        int ports = pure.Outputs.Length;
        int arguments = call.Slots.Length - ports;
        int omitted = pure.Name switch
        {
            "histogram" when pure.Inputs is [.., { Name: "weight", Nullable: true }] &&
                arguments == pure.Inputs.Length - 1 => 1,
            "batch_norm_update_stats" or "batch_norm_gather_stats" or "batch_norm_gather_stats_with_counts" => 2,
            "native_batch_norm" or "native_batch_norm_backward" => 2,
            "_native_multi_head_attention" or "_embedding_bag" or "_embedding_bag_forward_only" => 1,
            _ => 0
        };
        if (ports is not (2 or 3 or 4 or 5) || first > region.Steps.Count - ports || call.Output != 0 ||
            call.Map != null || arguments != pure.Inputs.Length - omitted)
            throw Unsupported();
        int[] operands = call.Slots[..arguments];
        for (int i = 0; i < ports; ++i)
        {
            int current = region.InputCount + first + i;
            var step = region.Steps[first + i];
            step.Validate(current);
            if (step.Call is not { Map: null } sibling || sibling.Name != call.Name ||
                sibling.Overload != call.Overload || sibling.Output != i ||
                !sibling.Slots.AsSpan().SequenceEqual(call.Slots) ||
                !SameSettings(call.Arguments.Values, sibling.Arguments.Values))
                throw Unsupported();
            int target = call.Slots[arguments + i];
            if (target < region.InputCount || target >= region.InputCount + first || operands.Contains(target))
                throw Unsupported();
            var allocation = region.Steps[target - region.InputCount].Call;
            if (AtenOperations.Kind(pure) == OperationKind.Unique &&
                (operands[0] >= region.InputCount || allocation?.Name != "new_zeros")) throw Unsupported();
            if (pure.Name == "mkldnn_linear_backward" && i == 0)
            {
                if (allocation is not { Name: "to_mkldnn", Overload: "", Map: null, Slots: [var seed] } ||
                    seed >= region.InputCount || operands[0] < region.InputCount ||
                    region.Steps[operands[0] - region.InputCount].Call is not
                        { Name: "to_mkldnn", Overload: "", Map: null, Slots: [var activation] } ||
                    activation != seed) throw Unsupported();
            }
            else if (allocation is not { Name: "new_zeros" or "clone", Overload: "", Map: null, Slots: [var source] } ||
                !operands.Contains(source)) throw Unsupported();
            use(target, current);
            foreach (int operand in operands) use(operand, current);
            rewritten.Add(current, new(new(pure.Name, pure.Overload, operands, attributes)
                { Output = i }, target, true));
        }

    }

    // IPC materializes a distinct array for each list-valued attribute.
    internal static bool SameSettings(AtenArgument[] a, AtenArgument[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; ++i)
        {
            if (a[i] is AtenIntegers left && b[i] is AtenIntegers right)
            {
                if (left.Name != right.Name || !left.Values.AsSpan().SequenceEqual(right.Values)) return false;
            }
            else if (a[i] != b[i] || a[i] is AtenNumber x && b[i] is AtenNumber y &&
                BitConverter.DoubleToInt64Bits(x.Value) != BitConverter.DoubleToInt64Bits(y.Value)) return false;
        }
        return true;
    }

    private static bool IsReduction(OperationKind? kind) =>
        kind is OperationKind.ArgMax or OperationKind.ArgMin or OperationKind.ReduceAll or OperationKind.ReduceAny or
            OperationKind.ReduceMax or OperationKind.ReduceMin or
            OperationKind.NaNSum or OperationKind.NaNMean or OperationKind.StandardDeviation or OperationKind.Variance or
            OperationKind.ReduceSum or OperationKind.ReduceProd or OperationKind.ReduceMean or
            OperationKind.ReduceLogSumExp or OperationKind.ReduceL2 or OperationKind.ReduceXor;

    // An overwritten allocation or a fused producer has already been checked
    // for type, axes, shape, aliases and exclusive use. Drop it before transport.
    // Preserve each retained source index and its original operator contract.
    internal static void Compact(Dictionary<int, Replacement>? writes, int arguments, int inputs,
        List<RegionStep> steps, int[] outputs, CancellationToken ct, HashSet<int>? fused = null)
    {
        if (fused == null && (writes == null || !writes.Values.Any(w => w.EraseOriginal || w.PrivateState != null))) return;
        int[] remap = new int[steps.Count];
        if (writes != null)
            foreach (var write in writes.Values)
            {
                if (write.EraseOriginal && write.Destination >= 0) remap[write.Destination - arguments] = -1;
                if (write.PrivateState is { } slots)
                    foreach (int slot in slots) remap[slot - arguments] = -1;
            }
        if (fused != null)
            foreach (int source in fused) remap[source - arguments] = -1;
        int retained = 0;
        for (int i = 0; i < steps.Count; ++i)
        {
            ct.ThrowIfCancellationRequested();
            if (remap[i] < 0) continue;
            var source = steps[i];
            // The private mask projection already copies the checked bytes.
            // Its only consumer is the exact clone proven by Prove. Forward
            // that fresh value rather than cloning an untyped byte payload.
            if (source.Operation is MatrixResultCopy && source.Inputs is [var input] &&
                input >= inputs && input < inputs + i &&
                writes?.GetValueOrDefault(input - inputs + arguments) is
                    { EraseOriginal: true, Call: { Name: AtenOperations.FusedDropout, Output: 1 } } &&
                remap[input - inputs] >= inputs && steps[remap[input - inputs] - inputs].Operation is MatrixResultCopy)
            {
                remap[i] = remap[input - inputs];
                continue;
            }
            steps[retained] = source with { Inputs = [.. source.Inputs.Select(Slot)] };
            remap[i] = inputs + retained++;
        }
        steps.RemoveRange(retained, steps.Count - retained);
        for (int i = 0; i < outputs.Length; ++i) outputs[i] = Slot(outputs[i]);

        int Slot(int id)
        {
            if (id < inputs) return id;
            int result = remap[id - inputs];
            return result > 0 ? result : throw Unsupported();
        }
    }

    private static NotSupportedException Unsupported() =>
        new("An ATen write requires an exclusive internal inference temporary and an unaliased consumer.");
}
