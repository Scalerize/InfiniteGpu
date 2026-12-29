using System.Collections.Frozen;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.Runtime;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.PythonBridge;

/// <summary>Bind the actual shapes on both sides of the worker boundary. No source-specific shape logic.</summary>
public sealed partial class FxBinding
{
    internal static readonly FrozenDictionary<FxOp, string> Names = new Dictionary<FxOp, string>
    {
        [FxOp.Sum] = "sum", [FxOp.Mean] = "mean", [FxOp.Max] = "amax", [FxOp.Min] = "amin",
        [FxOp.Product] = "prod", [FxOp.Square] = "square", [FxOp.Sin] = "sin", [FxOp.Cos] = "cos",
        [FxOp.Abs] = "abs", [FxOp.Acos] = "acos", [FxOp.Acosh] = "acosh", [FxOp.Asin] = "asin",
        [FxOp.Asinh] = "asinh", [FxOp.Atan] = "atan", [FxOp.Atanh] = "atanh", [FxOp.Ceil] = "ceil",
        [FxOp.Cosh] = "cosh", [FxOp.Erf] = "erf", [FxOp.Exp] = "exp", [FxOp.Floor] = "floor",
        [FxOp.Log] = "log", [FxOp.Neg] = "neg", [FxOp.Reciprocal] = "reciprocal", [FxOp.Relu] = "relu",
        [FxOp.Round] = "round", [FxOp.Sigmoid] = "sigmoid", [FxOp.Sign] = "sign", [FxOp.Sinh] = "sinh",
        [FxOp.Sqrt] = "sqrt", [FxOp.Tan] = "tan", [FxOp.Tanh] = "tanh", [FxOp.LogicalNot] = "logical_not",
        [FxOp.IsNaN] = "isnan", [FxOp.Multiply] = "mul", [FxOp.Add] = "add", [FxOp.Subtract] = "sub",
        [FxOp.Divide] = "div", [FxOp.Power] = "pow", [FxOp.Minimum] = "minimum", [FxOp.Maximum] = "maximum",
        [FxOp.Equal] = "eq", [FxOp.Greater] = "gt", [FxOp.GreaterOrEqual] = "ge", [FxOp.Less] = "lt",
        [FxOp.LessOrEqual] = "le", [FxOp.LogicalAnd] = "logical_and", [FxOp.LogicalOr] = "logical_or",
        [FxOp.LogicalXor] = "logical_xor", [FxOp.MatMul] = "matmul", [FxOp.Softmax] = "softmax",
        [FxOp.LogSoftmax] = "log_softmax"
    }.ToFrozenDictionary();

    public Region Program { get; }
    public IReadOnlyList<byte[]> Data { get; }
    public IReadOnlyList<int> Outputs { get; }

    // This covers intermediate activations and workspace. The smaller input and output
    // transfer limits remain independent of a provider's working set.
    public const long DesktopRegionBytes = 128L << 20;

    /// <summary>Apply the same phase and graph checks in the isolated worker and its host.
    /// The host takes the training permission from the task, never from callable metadata.</summary>
    public static FxBinding ForExecution(FxRegion region, IReadOnlyList<FxTensor> inputs, long maxBytes,
        bool training, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(region);
        var phase = region.ResolvePhase(training);
        var binding = new FxBinding(region, inputs, maxBytes, ct, phase);
        if (phase != RegionPhase.Inference && binding.Program.Steps.Any(s =>
                s.Operation is MatrixRoutine or NuclearNorm or FourierTransform or WindowedFourier or AffineSimulation or QuantizedTensorOperation or
                    MovingQuantization or QuantizationSearch or SparseIndexTransform or SparseMatrix or RaggedBatch or PackedSequence))
            throw new NotSupportedException("This managed kernel has no qualified automatic adjoint.");
        if (binding.Program.Values.Any(v => v.Type is ScalarType.Complex64 or ScalarType.Int8 or ScalarType.UInt8 or ScalarType.Float64))
        {
            foreach (var step in binding.Program.Steps)
                foreach (int slot in step.Inputs)
                    if (binding.Program.Values[slot].Type == ScalarType.Complex64 &&
                        step.Operation is not (FourierTransform or WindowedFourier or MatrixResultCopy or MatrixRoutine { ConvertsComplex: true }) ||
                        binding.Program.Values[slot].Type == ScalarType.Float64 && step.Operation is not (QuantizedTensorOperation or MatrixResultCopy or
                    DoubleArithmetic or TensorSeries { Kind: OperationKind.ReduceXor }) ||
                        binding.Program.Values[slot].Type is ScalarType.Int8 or ScalarType.UInt8 &&
                        step.Operation is not (QuantizedTensorOperation or MatrixResultCopy or MatrixRoutine
                            { Function: MatrixFunction.IntegerProduct or MatrixFunction.WeightInt8 } or
                            MatrixRoutine { Structured: true } or MatrixRoutine { Tiled: true }) &&
                        !(step.Operation is MatrixRoutine { Function: MatrixFunction.DynamicInt8 } &&
                            slot == step.Inputs[1] && binding.Program.Values[slot] is { Type: ScalarType.Int8, IsAffineQuantized: false }) &&
                        !(step.Operation is MatrixRoutine { Function: MatrixFunction.DynamicInt4 or MatrixFunction.WeightInt4 } &&
                            slot == step.Inputs[1] && binding.Program.Values[slot] is { Type: ScalarType.UInt8, IsAffineQuantized: false }) &&
                        !(step.Operation is MatrixRoutine { MixedPrecision: true } &&
                            slot == step.Inputs[1] && binding.Program.Values[slot] is { Type: ScalarType.UInt8, IsAffineQuantized: false }) &&
                        !(step.Operation is MatrixRoutine { Function: MatrixFunction.WeightInt4Split } &&
                            slot == step.Inputs[3] && binding.Program.Values[slot] is { Type: ScalarType.Int8, IsAffineQuantized: false }) &&
                        !(step.Operation is SparseMatrix { IsSource: false } sparse &&
                            sparse.RequiresRecords(step.Inputs.IndexOf(slot))) &&
                        !(step.Operation is RaggedBatch batch && batch.NeedsBuffer(step.Inputs.IndexOf(slot))) &&
                        !(step.Operation is MovingQuantization && (slot == step.Inputs[1] || slot == step.Inputs[2]) &&
                            binding.Program.Values[slot] is { Type: ScalarType.UInt8, IsAffineQuantized: false }) &&
                        !(step.Operation is TensorSeries { Kind: OperationKind.MaskScale, Variant: true } &&
                            slot == step.Inputs[1] && binding.Program.Values[slot] is { Type: ScalarType.UInt8, IsAffineQuantized: false }))
                        throw new NotSupportedException("This operation does not accept a complex or signed-byte payload.");
        }
        long remaining = FxTensor.MaximumBytes;
        for (int i = 0; i < inputs.Count; ++i)
            if ((remaining -= inputs[i].Data.Length) < 0)
                throw new InvalidDataException("FX input budget exceeded.");
        // Autograd saves both inputs and forward values for one backward invocation.
        // Check the physical result layout before a provider can allocate the tensors.
        if (phase != RegionPhase.Forward) remaining = FxTensor.MaximumBytes;
        foreach (int slot in binding.Outputs)
        {
            var value = binding.Program.Values[slot];
            if (value.Type is ScalarType.Int8 or ScalarType.UInt8 or ScalarType.Float64 &&
                (slot < binding.Program.InputCount || binding.Program.Steps[slot - binding.Program.InputCount].Operation
                    is not (QuantizedTensorOperation or MatrixResultCopy or MatrixRoutine
                        { Function: MatrixFunction.PackInt4 or MatrixFunction.PackStructured } or
                        MatrixRoutine { Tiled: true } or DoubleArithmetic)) ||
                value.Type == ScalarType.Complex64 &&
                (slot < binding.Program.InputCount || binding.Program.Steps[slot - binding.Program.InputCount].Operation is not
                    (FourierTransform or WindowedFourier or MatrixResultCopy or MatrixRoutine { Function: MatrixFunction.Eigen }
                        or MatrixRoutine { ConvertsComplex: true })))
                throw new InvalidDataException("Invalid origin for a complex or quantized FX output.");
            if (FxTensor.ResultType(value) is FxElementType.Int64 or FxElementType.Int32 &&
                (phase != RegionPhase.Inference || binding.IndexLimit(slot) is < 1))
                throw new NotSupportedException("An FX integer result needs an approved inference operation.");
            if (value.Dimensions.Length > 8 || (remaining -= value.Bytes) < 0)
                throw new InvalidDataException("FX result exceeds the transfer or saved activation budget.");
        }
        return binding;
    }

    public FxBinding(FxRegion region, IReadOnlyList<FxTensor> inputs, long maxBytes, CancellationToken ct,
        RegionPhase phase = RegionPhase.Inference)
    {
        ct.ThrowIfCancellationRequested();
        if (inputs.Count != region.InputCount || !FxRegion.ValidSize(inputs.Count, region.Steps.Count, region.Outputs.Count))
            throw new InvalidDataException("Invalid FX invocation.");
        var data = new List<byte[]>(inputs.Count);
        var specs = new List<TensorSpec>(inputs.Count);
        foreach (var input in inputs)
        {
            specs.Add(input.Specification());
            data.Add(input.Data);
        }

        if (FxLayerImport.Convert(region,specs,data,phase,maxBytes,ct) is { } converted)
        {
            Program = converted;
            Program.ValidateIndexedInputs(data,ct);
            Outputs = converted.Outputs;
            Data = data.AsReadOnly();
            return;
        }
        region = FxLayerPacking.Fold(region,specs,phase);
        int nextWord = FxSampling.FirstWord(region);
        var privateWrites = FxPrivateWrites.Prove(region, phase, ct);
        var cellSteps = CellStep.Prove(region, phase, ct);
        HashSet<int>? observerClones = null;
        if (privateWrites != null)
            foreach (var write in privateWrites.Values)
                if (write.PrivateState is { } slots) (observerClones ??= []).UnionWith(slots);
        HashSet<int>? fused = null;
        var adjointSlots = FxLayerAdjoints.Verify(region,phase,ref fused,ct);
        int maskedCoordinates = 0;
        var constants = new Dictionary<(ScalarType, long), int>();
        HashSet<int>? metadataInputs = null;
        var shapes = region.Steps.Any(s => s.Op == FxOp.Aten) ? new List<TensorSpec>(specs) : null;
        var steps = new List<RegionStep>(region.Steps.Count);
        var strided = new HashSet<int>();
        HashSet<int>? blocked = null;
        foreach (var step in region.Steps)
        {
            ct.ThrowIfCancellationRequested();
            int current = inputs.Count + steps.Count;
            step.Validate(current);
            if (step.Call is { } source)
            {
                var rewrite = privateWrites?.GetValueOrDefault(current);
                var call = rewrite?.Call ?? source;
                if (AtenOperations.ForwardLayer(source.Name) != null)
                {
                    if (adjointSlots == null || !adjointSlots.TryGetValue(current,out var layerOperands))
                        throw new NotSupportedException("Unpaired recurrent reserve.");
                    call = call with { Slots = layerOperands };
                }
                if (AtenOperations.IsBatchWrapper(source.Resolve()) || AtenOperations.IsLayerWrapper(source.Name))
                {
                    if (phase != RegionPhase.Inference || source.Map != null || source.Slots.Length == 0)
                        throw new NotSupportedException("This layer requires explicit tensor projections.");
                    if (AtenOperations.PrivateReserve(source.Resolve(),source.Output))
                    {
                        // Compact rejects reads of these undefined projections. No fabricated
                        // statistics, vendor workspace or backend index can escape the graph.
                        if (region.Outputs.Contains(current) || source.Output == 0 || current - inputs.Count < source.Output ||
                            region.Steps[current - inputs.Count - source.Output].Call is not { Output: 0 } leader ||
                            leader.Name != source.Name || leader.Overload != source.Overload ||
                            !leader.Slots.SequenceEqual(source.Slots) ||
                            !FxPrivateWrites.SameSettings(leader.Arguments.Values,source.Arguments.Values))
                            throw new NotSupportedException("A layer reserve cannot leave its native implementation.");
                        if (rewrite is { Destination: >= 0 } hidden)
                        {
                            var allocated = shapes![hidden.Destination];
                            var required = AtenOperations.ReserveType(source.Name,source.Output);
                            if (allocated.Type != required || allocated.IsAffineQuantized || allocated.Dimensions is not [1])
                                throw new NotSupportedException("Invalid private layer workspace.");
                        }
                        (fused ??= []).Add(current);
                        shapes!.Add(shapes![call.Slots[0]]);
                        steps.Add(new(new TensorOperation(OperationKind.Identity), [call.Slots[0]]));
                        continue;
                    }
                    if (call.Name is "cudnn_batch_norm_backward" or "_batch_norm_impl_index_backward" or "batch_norm_backward")
                    {
                        if (call.Slots.Length != 6 || (uint)call.Slots[5] >= inputs.Count)
                            throw new NotSupportedException("Expected an external opaque reserve.");
                        (metadataInputs ??= []).Add(call.Slots[5]);
                    }
                }
                if (source is { Name: "clone", Slots: [var projected] } &&
                    FxPrivateWrites.Terminal(privateWrites?.GetValueOrDefault(projected)))
                {
                    // Prove guarantees a sole contiguous clone. The fresh output
                    // of the terminal selection already has that layout.
                    (fused ??= []).Add(projected);
                    shapes!.Add(shapes![projected]);
                    steps.Add(steps[projected - inputs.Count]);
                    _denseSelection = true;
                    continue;
                }
                var cellStep = cellSteps?.GetValueOrDefault(current);
                if (cellStep != null) call = source with { Slots = cellStep.Slots };
                bool blockedInput = blocked != null && source.Slots.Any(blocked.Contains);
                bool layoutCall = AtenOperations.IsBlockedLayout(source.Name) ||
                    blockedInput && source is { Name: "to_dense" or "_to_dense", Overload: "" };
                if (layoutCall)
                {
                    if (phase != RegionPhase.Inference || source.Map != null ||
                        call.Name != source.Name && !(source.Name == "_mkldnn_transpose_" &&
                        call.Name == "_mkldnn_transpose" && rewrite != null) ||
                        call.Overload != "" || rewrite != null && (blocked?.Contains(rewrite.Destination) == true) !=
                            AtenOperations.BlockedResult(call.Name, call.Output))
                        throw new NotSupportedException("A blocked operation requires a proven internal layout.");
                    for (int port = 0; port < call.Slots.Length; ++port)
                        if (!(port == 1 && call.Name == "mkldnn_convolution") &&
                            (blocked?.Contains(call.Slots[port]) == true) != AtenOperations.BlockedOperand(call.Name, port))
                            throw new NotSupportedException("Incorrect blocked tensor operand.");
                    if (AtenOperations.BlockedResult(call.Name, call.Output))
                    {
                        if (region.Outputs.Contains(current))
                            throw new NotSupportedException("A blocked tensor cannot cross a region port.");
                        (blocked ??= []).Add(current);
                    }
                }
                else if (blockedInput)
                    throw new NotSupportedException("An ordinary tensor consumer cannot inspect blocked storage.");
                if (source.Name == "_make_dep_token" || AtenOperations.IsDenseAllocation(source.Resolve()))
                {
                    // This storage has no data value of its own. It may only
                    // disappear into a full overwrite by an admitted dense input.
                    if (phase != RegionPhase.Inference || rewrite != null || source.Map != null ||
                        privateWrites?.GetValueOrDefault(current + 1) is not
                        {
                            Destination: var storageDestination, EraseOriginal: true,
                            Call: { Name: "clone", Overload: "", Map: null, Slots: [var initialized] }
                        } || storageDestination != current || (uint)initialized >= inputs.Count)
                        throw new NotSupportedException("An allocation must be overwritten by a private copy.");
                    if (source.Name == "_make_dep_token")
                    {
                        source.Arguments.Validate(source.Resolve());
                        if (source.Arguments.Values.Any(a => a is not (AtenNone or
                            AtenType { Name: "dtype", Value: ScalarType.Float32 } or
                            AtenFlag { Name: "pin_memory", Value: false })) ||
                            shapes![initialized] is not { Type: ScalarType.Float32, Dimensions.Length: 0 })
                            throw new NotSupportedException("A dependency allocation requires a private scalar.");
                    }
                    else
                    {
                        AtenOperations.ValidateDenseAllocation(source.Resolve(), source.Arguments, source.Slots,
                            shapes![initialized], inputs.Count, shapes);
                        if (source.Resolve().WritesState) (fused ??= []).Add(current - 1);
                    }
                    shapes!.Add(shapes![initialized]);
                    steps.Add(new(new TensorOperation(OperationKind.Identity), [initialized]));
                    continue;
                }
                bool scratch = AtenOperations.IsQuantizedAllocation(source.Resolve());
                if (scratch)
                {
                    // The sole consumer overwrites every byte. Bind its typed
                    // shape here too, retaining the allocation contract only
                    // until Compact removes the unobservable destination.
                    if (phase != RegionPhase.Inference || rewrite != null || source.Map != null ||
                        privateWrites?.GetValueOrDefault(current + 1) is not { EraseOriginal: true } write ||
                        write.Destination != current || write.Call.Map != null ||
                        write.Call.Slots.Any(slot => slot >= current))
                        throw new NotSupportedException("Uninitialized quantized storage cannot be observed.");
                    if (source.Resolve().WritesState) (fused ??= []).Add(current - 1);
                    call = write.Call;
                }
                if (AtenOperations.IsComponentView(call.Resolve()) &&
                    (steps.Count + 1 >= region.Steps.Count || region.Outputs.Contains(current) ||
                    region.Steps[steps.Count + 1].Call is not { Name: "clone", Map: null, Slots: [var detached] } ||
                    detached != current))
                    throw new NotSupportedException("A borrowed sparse component must be copied privately.");
                // Compact will remove this identical private allocation.
                int preceding = steps.Count - (rewrite?.EraseOriginal == true &&
                    (AtenOperations.OwnsSparseResult(call.Resolve()) || AtenOperations.OwnsBatchResult(call.Resolve())) ? 2 : 1);
                FxAtenCall? wrappedPack = null;
                if (call.Name == "_wrapped_linear_prepack")
                {
                    if (phase != RegionPhase.Inference || call.Map != null || call.Slots.Length != 4 ||
                        call.Slots.Any(slot => slot >= inputs.Count) || region.Outputs.Contains(current) ||
                        steps.Count + 1 >= region.Steps.Count || region.Steps[steps.Count + 1].Call is not
                        { Name: "_wrapped_quantized_linear_prepacked", Map: null, Slots: [_, _, _, var logicalPack, _, _] } ||
                        logicalPack != current)
                        throw new NotSupportedException("A quantized linear wrapper requires a single private consumer.");
                    (fused ??= []).Add(current);
                    shapes!.Add(shapes![call.Slots[0]]);
                    steps.Add(new(new TensorOperation(OperationKind.Identity), [call.Slots[0]]));
                    continue;
                }
                if (call.Name == "_wrapped_quantized_linear_prepacked")
                {
                    if (call.Map != null || steps.Count == 0 || call.Slots is not
                            [var input8, var sx8, var zx8, var container8, var sy8, var zy8] ||
                        container8 != current - 1 || input8 >= inputs.Count || sx8 >= inputs.Count ||
                        zx8 >= inputs.Count || sy8 >= inputs.Count || zy8 >= inputs.Count ||
                        region.Steps[steps.Count - 1].Call is not { Name: "_wrapped_linear_prepack" } packedSource)
                        throw new NotSupportedException("Only local logical weight and activation tensors are accepted.");
                    wrappedPack = packedSource;
                    call = call with { Slots = [input8, sx8, zx8, .. packedSource.Slots, sy8, zy8] };
                }
                if (call.Name == AtenOperations.WeightQuantization)
                {
                    if (phase != RegionPhase.Inference || call.Map != null || call.Slots is not [var weights] ||
                        call.Output is not (0 or 1))
                        throw new NotSupportedException("Expected a dense weight matrix.");
                    if (call.Output == 1)
                    {
                        // Offsets read the quantized bytes of this exact producer, including its
                        // zero point. Never run the range scan or quantizer twice.
                        if (steps.Count == 0 || region.Steps[steps.Count - 1].Call is not
                            { Name: AtenOperations.WeightQuantization, Output: 0, Slots: [var matrixInput] } ||
                            weights != matrixInput || steps[^1].Operation is not
                            QuantizedTensorOperation { Function: AffineFunction.WeightQuantize })
                            throw new NotSupportedException("Missing the matching quantization step.");
                        call = call with { Slots = [current - 1] };
                    }
                }
                FxAtenCall? bytePack = null;
                if (call.Name == "fbgemm_pack_quantized_matrix" && cellStep == null)
                {
                    if (phase != RegionPhase.Inference || call.Map != null || call.Slots is not [var codes] ||
                        codes >= inputs.Count || region.Outputs.Contains(current) ||
                        steps.Count + 1 >= region.Steps.Count ||
                        region.Steps[steps.Count + 1].Call is not { Map: null, Slots: [_, var w, var handle, _, _] } next ||
                        w != codes || handle != current || !AtenOperations.IsByteLinear(next.Resolve()))
                        throw new NotSupportedException("Packed int8 weights require a matching private consumer.");
                    (fused ??= []).Add(current);
                    shapes!.Add(shapes![codes]);
                    steps.Add(new(new TensorOperation(OperationKind.Identity), [codes]));
                    continue;
                }
                if (AtenOperations.IsByteLinear(call.Resolve()))
                {
                    if (call.Map != null || steps.Count == 0 || call.Slots is not [var x8, var w8, var packed8, var offsets8, var bias8] ||
                        packed8 != current - 1 || x8 >= inputs.Count || offsets8 >= inputs.Count || bias8 >= inputs.Count ||
                        region.Steps[steps.Count - 1].Call is not { Name: "fbgemm_pack_quantized_matrix",
                            Slots: [var base8] } source8 || w8 != base8)
                        throw new NotSupportedException("Expected private int8 packing of the same logical weights.");
                    bytePack = source8;
                    call = call with { Slots = [x8, w8, offsets8, bias8] };
                }
                if (call.Name == "fbgemm_pack_gemm_matrix_fp16")
                {
                    // Both the packed object and its private clone disappear
                    // before dispatch. Only logical FP32 weights are serialized.
                    if (phase != RegionPhase.Inference || call.Arguments.Values.Length != 0)
                        throw new NotSupportedException("Packed FP16 weights require inference.");
                    (fused ??= []).Add(current - 1);
                    fused.Add(current);
                    shapes!.Add(shapes![current - 1]);
                    steps.Add(new(new TensorOperation(OperationKind.Identity), [current - 1]));
                    continue;
                }
                if (AtenOperations.IsHalfLinear(call.Resolve()))
                {
                    if (call.Map != null || call.Arguments.Values.Length != 0 ||
                        steps.Count < 2 || call.Slots is not [var operand, var weight, ..] ||
                        call.Slots.Length > 3 || weight != current - 1 || operand >= inputs.Count ||
                        call.Slots.Length == 3 && call.Slots[2] >= inputs.Count ||
                        region.Steps[steps.Count - 1].Call?.Name != "fbgemm_pack_gemm_matrix_fp16" ||
                        region.Steps[steps.Count - 2].Call is not { Name: "clone", Slots: [var original] })
                        throw new NotSupportedException("Expected private FP16 packing of logical weights.");
                    call = call with { Slots = [operand, original, .. call.Slots.AsSpan(2)] };
                }
                if (AtenOperations.IsStructuredMatrix(call.Name) && phase != RegionPhase.Inference)
                    throw new NotSupportedException("Integer sparse matrices require an inference graph.");
                if (call.Name == "_cslt_compress")
                {
                    if (call.Map != null || call.Arguments.Values is not [] || call.Slots is not [var logicalWeight] ||
                        logicalWeight >= inputs.Count || region.Outputs.Contains(current) ||
                        steps.Count + 1 >= region.Steps.Count ||
                        region.Steps[steps.Count + 1].Call is not
                        { Name: "_cslt_sparse_mm", Map: null, Slots: [var packedWeight, _] } || packedWeight != current)
                        throw new NotSupportedException("A hardware compression needs its own adjacent consumer.");
                    (fused ??= []).Add(current);
                    shapes!.Add(shapes![logicalWeight]);
                    steps.Add(new(new TensorOperation(OperationKind.Identity), [logicalWeight]));
                    continue;
                }
                FxAtenCall? structuredPack = null;
                if (call.Name == "_cslt_sparse_mm")
                {
                    if (call.Map != null || call.Slots is not [var packedA, var denseB] || packedA != current - 1 ||
                        denseB >= packedA || steps.Count == 0 || region.Steps[steps.Count - 1].Call is not
                        { Name: "_cslt_compress", Slots: [var sourceA] } pairedSource)
                        throw new NotSupportedException("The product needs its own private structured compression.");
                    structuredPack = pairedSource;
                    call = call with { Slots = [sourceA, denseB] };
                }
                if (call.Name is "_dyn_quant_pack_4bit_weight" or "_convert_weight_to_int4pack")
                {
                    bool logicalCodes = call.Name == "_convert_weight_to_int4pack";
                    if (phase != RegionPhase.Inference || call.Map != null ||
                        (logicalCodes ? call.Slots.Length != 1 : call.Slots.Length is not (2 or 3)) ||
                        call.Slots.Any(slot => slot >= inputs.Count) || region.Outputs.Contains(current) ||
                        steps.Count + 1 >= region.Steps.Count ||
                        region.Steps[steps.Count + 1].Call is not { Map: null } consumer ||
                        (logicalCodes ? consumer is not { Name: "_weight_int4pack_mm", Slots.Length: 3 } :
                            consumer is not { Name: "_dyn_quant_matmul_4bit", Slots.Length: 2 }) ||
                        consumer.Slots[1] != current)
                        throw new NotSupportedException("Opaque int4 weights must stay private to their paired product.");
                    // This temporary only occupies the original FX slot. Compact drops
                    // it and rejects every additional reference before dispatch.
                    (fused ??= []).Add(current);
                    shapes!.Add(shapes![call.Slots[0]]);
                    steps.Add(new(new TensorOperation(OperationKind.Identity), [call.Slots[0]]));
                    continue;
                }
                FxAtenCall? nibblePack = null;
                if (call.Name == "_weight_int4pack_mm")
                {
                    if (call.Map != null || call.Slots is not [var nibbleInput, var deviceBlock, var nibbleParameters] ||
                        deviceBlock != current - 1 || steps.Count == 0 ||
                        region.Steps[steps.Count - 1].Call is not { Name: "_convert_weight_to_int4pack",
                            Slots: [var sourceCodes] } packedCodes)
                        throw new NotSupportedException("The product needs its own private weight conversion.");
                    nibblePack = packedCodes;
                    call = call with { Slots = [nibbleInput, sourceCodes, nibbleParameters] };
                }
                FxAtenCall? dynamicPack = null;
                if (call.Name == "_dyn_quant_matmul_4bit")
                {
                    if (call.Slots is not [var activationSlot, var packSlot] || packSlot != current - 1 ||
                        activationSlot >= packSlot || steps.Count == 0 || call.Map != null ||
                        region.Steps[steps.Count - 1].Call is not { Name: "_dyn_quant_pack_4bit_weight" } packSource)
                        throw new NotSupportedException("Expected a matching int4 weight producer.");
                    dynamicPack = packSource;
                    call = call with { Slots = [activationSlot, .. packSource.Slots] };
                }
                if (call.Name == "_weight_int4pack_mm_for_cpu")
                {
                    if (call.Slots is not [var activation, var packed, var qparams] || packed < inputs.Count ||
                        steps[packed - inputs.Count] is not
                        { Operation: MatrixRoutine { Function: MatrixFunction.PackInt4 }, Inputs: [var codeSlot] } ||
                        codeSlot < 0 || call.Map != null)
                        throw new NotSupportedException("CPU int4 weights require a matching pack in the same graph.");
                    // The ordered logical codes carry no platform-specific packed layout.
                    // An externally observed pack still needs to pass the standalone tile check.
                    if (!region.Outputs.Contains(packed)) (fused ??= []).Add(packed);
                    call = call with { Slots = [activation, codeSlot, qparams] };
                }
                if (call.Name == AtenOperations.FusedDropout)
                {
                    if (phase != RegionPhase.Inference || call.Map != null || call.Slots is not [var activationSlot] ||
                        activationSlot >= inputs.Count || call.Output is not (0 or 1))
                        throw new NotSupportedException("A dropout draw requires an external dense activation.");
                    if (call.Output == 1 && (steps.Count == 0 ||
                        region.Steps[steps.Count - 1].Call is not { Name: AtenOperations.FusedDropout, Output: 0 } dropoutSource ||
                        dropoutSource.Overload != source.Overload || !dropoutSource.Slots.SequenceEqual(source.Slots) ||
                        !FxPrivateWrites.SameSettings(dropoutSource.Arguments.Values, source.Arguments.Values)))
                        throw new InvalidDataException("The dropout mask must belong to this draw.");
                    int maskSlot = call.Output == 0 ? nextWord++ : nextWord - 1;
                    if ((uint)maskSlot >= region.InputCount || inputs[maskSlot].Type != FxElementType.UInt8 ||
                        call.Output == 0 && inputs[maskSlot].Data.AsSpan().ContainsAnyExcept((byte)0, (byte)1))
                        throw new InvalidDataException("Invalid dropout mask.");
                    call = call with { Slots = [activationSlot, maskSlot] };
                }
                if (AtenOperations.IsRandomActivation(call.Name))
                {
                    if (phase != RegionPhase.Inference || call.Map != null || call.Slots.Length != 2 ||
                        call.Slots.Any(slot => slot >= inputs.Count))
                        throw new NotSupportedException("Randomized activations require external dense tensors.");
                    if (AtenOperations.DrawsSlopes(call.Name,call.Arguments))
                    {
                        int words;
                        if (call.Output == 0) words = nextWord++;
                        else
                        {
                            // The noise port owns no draws. Both projections see
                            // exactly the same ordered set of nonpositive lanes.
                            if (steps.Count == 0 || region.Steps[steps.Count-1].Call is not { Output: 0 } previous ||
                                previous.Name != call.Name || !previous.Slots.SequenceEqual(call.Slots) ||
                                !previous.Arguments.Values.SequenceEqual(call.Arguments.Values)) throw new InvalidDataException();
                            words = nextWord-1;
                        }
                        if ((uint)words >= region.InputCount || inputs[words].Type != FxElementType.Int64)
                            throw new NotSupportedException("Missing or mistyped random slopes.");
                        call = call with { Slots = [.. call.Slots, words] };
                    }
                }
                if (AtenOperations.IsSample(call.Resolve()))
                {
                    var expectedWord = AtenOperations.UsesWideSamples(call.Resolve())
                        ? FxElementType.Int64 : FxElementType.Int32;
                    if (phase != RegionPhase.Inference || nextWord >= region.InputCount ||
                        inputs[nextWord].Type != expectedWord || call.Map != null)
                        throw new NotSupportedException("Missing, mistyped or out-of-phase distribution words.");
                    call = call with { Slots = [.. call.Slots, nextWord++] };
                }
                if (source.Name == "fill_diagonal_")
                {
                    if (rewrite == null || call.Slots is not [var baseSlot, var cloneSlot] ||
                        cloneSlot != current - 1 || shapes![baseSlot] is not
                        { Type: ScalarType.Float32, VariableAxis: null } baseMatrix ||
                        !shapes[cloneSlot].Matches(baseMatrix)) throw new NotSupportedException("Invalid private diagonal.");
                    var entries = AtenOperations.DiagonalValues(source.Arguments, baseMatrix.Dimensions.AsSpan());
                    steps[^1] = new(entries, [baseSlot]) { SourceIndex = steps.Count - 1 };
                    shapes[cloneSlot] = RegionShapes.Infer(entries, [baseMatrix]);
                }
                var args = Array.ConvertAll(call.Slots, i => shapes![i]);
                if (AtenOperations.IsPrivateStorage(source.Resolve()) && (rewrite == null || args.Length != 2 ||
                    args[0].Type != ScalarType.Float32 || args[0].VariableAxis != null ||
                    args[0].Dimensions is not [var ownedSize] || !args[0].Matches(args[1]) ||
                    source.Arguments.Values is [_, AtenIntegers { Values: [var requestedSize] }, _] && requestedSize != ownedSize))
                    throw new NotSupportedException("A private assignment cannot resize or reinterpret tensor storage.");
                if (source.Name == "_copy_from_and_resize")
                {
                    if (rewrite is not { EraseOriginal: true } || args is not [{ Type: ScalarType.Float32, VariableAxis: null }] ||
                        shapes![rewrite.Destination] is not { Type: ScalarType.Float32, VariableAxis: null })
                        throw new NotSupportedException("A resize copy requires a private dense FP32 destination.");
                    (metadataInputs ??= []).Add(region.Steps[rewrite.Destination - inputs.Count].Input);
                }
                if (source.Name == "_copy_from" && (rewrite == null || args.Length != 2 ||
                    args[0].Type != ScalarType.Float32 || args[0].VariableAxis != null || !args[0].Matches(args[1])))
                    throw new NotSupportedException("Synchronous copies require equal, dense FP32 operands.");
                if (call.Name == "choose_qparams_optimized" && (call.Slots.Length != 1 || call.Slots[0] >= inputs.Count))
                    throw new NotSupportedException("Quantization search requires a checked contiguous input.");
                if (AtenOperations.IsScanHelper(source.Resolve()) &&
                    (rewrite == null || args is not [{ Type: ScalarType.Float32, VariableAxis: null } scanInput] ||
                        source.Arguments.Values is not [AtenInteger { Name: "dim", Value: var scanAxis }] ||
                        (ulong)scanAxis >= (uint)scanInput.Dimensions.Length))
                    throw new NotSupportedException("A cumulative helper requires a valid, normalized axis and two private outputs.");
                if (source is { Name: "set_", Overload: "source_Tensor_storage_offset" } &&
                    (source.Arguments.Values.OfType<AtenIntegers>().SingleOrDefault(a => a.Name == "size") is not { } extents ||
                        !extents.Values.AsSpan().SequenceEqual(args[1].Dimensions.AsSpan())))
                    throw new NotSupportedException("A storage assignment requires the exact private source shape.");
                if (call.Name == "slice_inverse")
                {
                    call.Arguments.Validate(call.Resolve());
                    if (args[1].Type != ScalarType.Float32 || args[1].VariableAxis != null ||
                        steps[^1].Operation is not SliceOperation)
                        throw new NotSupportedException("Expected a checked FP32 slice of the same input.");
                    (fused ??= []).Add(call.Slots[0]);
                }
                if (call.Name == "_nested_get_values" && (region.Outputs.Contains(current) ||
                    steps.Count + 1 >= region.Steps.Count ||
                    region.Steps[steps.Count + 1].Call is not { Name: "clone", Slots: [var packedView] } ||
                    packedView != current))
                    throw new NotSupportedException("A jagged values view requires an independent output copy.");
                // The four private statistic clones are validated by Prove and
                // disappear before execution. Preserve their shapes until Compact.
                if (observerClones?.Contains(current) == true)
                {
                    shapes!.Add(args[0]);
                    steps.Add(new(new TensorOperation(OperationKind.Identity), [call.Slots[0]]));
                    continue;
                }
                // Private matrix destinations can carry a dtype unsupported by ordinary fill kernels.
                // A proven single writer checks size and dtype below. Compact removes the allocation
                // before creating any executable region, so no fill kernel is needed or admitted.
                if (call is { Name: "new_zeros", Overload: "", Slots.Length: 1 } &&
                    privateWrites != null && privateWrites.Values.Any(write =>
                        write.Destination == current && write.EraseOriginal &&
                        (write.Call.Name is "_fused_moving_avg_obs_fq_helper_functional" or AtenOperations.FusedDropout or "frexp" or "multinomial" ||
                            AtenOperations.IsLayerWrapper(write.Call.Name) ||
                            AtenOperations.IsBatchWrapper(write.Call.Resolve()) ||
                            write.Call.Name == "_native_batch_norm_legit_functional" ||
                            FxPrivateWrites.Terminal(write) ||
                            AtenOperations.Kind(write.Call.Resolve()) is OperationKind.LinearAlgebra or OperationKind.Fourier or OperationKind.BitCast ||
                            AtenOperations.IsAffineSimulation(write.Call.Resolve()) || AtenOperations.IsQuantizedTensor(write.Call.Resolve()))))
                {
                    if (call.Arguments.Values.Any(a => a.Name is not ("size" or "dtype")) ||
                        call.Arguments.Values.OfType<AtenIntegers>().SingleOrDefault(a => a.Name == "size") is not { } size)
                        throw new InvalidDataException("A private matrix destination requires a fixed shape.");
                    var type = call.Arguments.Values.OfType<AtenType>().SingleOrDefault()?.Value ?? args[0].Type;
                    shapes!.Add(new TensorSpec(type, size.Values));
                    steps.Add(new(new TensorOperation(OperationKind.Identity), [call.Slots[0]]));
                    continue;
                }
                if (source.MapSource is { } mapped && AtenOperations.HasSharedScalar(mapped) &&
                    (args.Length != 2 || !args[1].Dimensions.IsEmpty))
                    throw new NotSupportedException("A tensor-list scalar must be zero-dimensional.");
                ReadOnlySpan<long> positions = default;
                if (call.Overload == "tensor_indices_or_sections" || call.Name == "_reshape_from_tensor" ||
                    call is { Name: "narrow", Overload: "Tensor" })
                {
                    // Shape control may only come from a checked external Int64 input.
                    if (call.Slots is not [_, var index] || (uint)index >= inputs.Count ||
                        inputs[index].Type != FxElementType.Int64 || inputs[index].Shape.Length > 1 ||
                        inputs[index].Data.Length > Region.MaximumOutputs * sizeof(long))
                        throw new NotSupportedException("Unsupported external shape or partition indices.");
                    positions = MemoryMarshal.Cast<byte, long>(inputs[index].Data);
                    if (phase == RegionPhase.Inference) (metadataInputs ??= []).Add(index);
                }
                if (call.Name == "_test_functorch_fallback")
                {
                    if (phase != RegionPhase.Inference || call.Slots is not [_, var witness] ||
                        (uint)witness >= inputs.Count) throw new NotSupportedException("Expected an external witness.");
                    (metadataInputs ??= []).Add(witness);
                }
                var target = cellStep != null
                    ? cellStep.Bind(source, args)
                    : layoutCall
                    ? AtenOperations.BindBlockedLayout(call.Resolve(), args, call.Arguments, call.Output,
                        RetainPoolPositions(region, current, source))
                    : wrappedPack != null
                    ? AtenOperations.BindWrappedProduct(wrappedPack.Resolve(), wrappedPack.Arguments, source.Resolve(), source.Arguments, args)
                    : bytePack != null
                    ? AtenOperations.BindByteProduct(bytePack.Resolve(), bytePack.Arguments, source.Resolve(), source.Arguments, args)
                    : AtenOperations.IsHalfLinear(call.Resolve())
                    ? AtenOperations.BindHalfProduct(call.Resolve(), args)
                    : structuredPack != null
                    ? AtenOperations.BindStructuredPair(structuredPack.Resolve(), source.Resolve(), source.Arguments, args)
                    : nibblePack != null
                    ? AtenOperations.BindStaticNibbleProduct(nibblePack.Resolve(), nibblePack.Arguments, source.Resolve(),
                        source.Arguments, args)
                    : dynamicPack != null
                    ? AtenOperations.BindDynamicProduct(dynamicPack.Resolve(), dynamicPack.Arguments, source.Resolve(),
                        source.Arguments, args)
                    : call.Name == "_test_check_tensor"
                    ? CheckPredicate(call, inputs, args)
                    : call.Name == "_add_batch_dim"
                    ? new AtenBinding(new TensorOperation(OperationKind.Identity), [0], [], args[0])
                    : call.Name == "_remove_batch_dim"
                    ? AtenOperations.BindRestoredAxis(args[0], region.Steps[steps.Count - 1].Call!.Arguments, call.Arguments)
                    : call.Name == "slice_inverse"
                    ? new AtenBinding(new TensorOperation(OperationKind.Identity), [1], [], args[1])
                    : rewrite != null && AtenOperations.PrivateUpdateKind(call.Resolve()) != null
                    ? AtenOperations.BindPrivateUpdate(call.Resolve(), args, call.Arguments, call.Output)
                    : AtenOperations.ForwardLayer(call.Name) != null
                    ? FxLayerAdjoints.Bind(call,args)
                    : call.Name is "_unsafe_masked_index" or "_unsafe_masked_index_put_accumulate"
                    ? MaskedCoordinates.Bind(call, args, phase, ref maskedCoordinates)
                    : call is { Name: "clone" or "_to_copy", Overload: "", Slots: [var pairSlot] } &&
                    pairSlot >= inputs.Count && AtenOperations.NeedsPrivateTypedCopy(region.Steps[pairSlot - inputs.Count].Call?.Name)
                    ? new AtenBinding(new MatrixResultCopy(), [0], [], args[0])
                    : call is { Name: "clone", Overload: "", Slots: [var exponentSlot], Arguments.Values.Length: 0 } &&
                    exponentSlot >= inputs.Count &&
                    steps[exponentSlot - inputs.Count].Operation is FloatDecomposition { Exponent: true }
                    ? new AtenBinding(new MatrixResultCopy(), [0], [], args[0])
                    : call is { Name: "clone", Overload: "", Slots: [var sourceSlot], Arguments.Values.Length: 0 } &&
                    privateWrites?.GetValueOrDefault(sourceSlot) is { EraseOriginal: true } producer &&
                    (producer.Call.Name is "_fused_moving_avg_obs_fq_helper_functional" or AtenOperations.FusedDropout ||
                        AtenOperations.Kind(producer.Call.Resolve()) is OperationKind.LinearAlgebra or OperationKind.Fourier or OperationKind.BitCast ||
                        AtenOperations.IsAffineSimulation(producer.Call.Resolve()) || AtenOperations.IsQuantizedTensor(producer.Call.Resolve()) ||
                        AtenOperations.IsAffineList(producer.Call.Resolve()))
                    ? new AtenBinding(new MatrixResultCopy(), [0], [], args[0])
                    : source.MapSource is { } vectorMap && AtenOperations.HasScaleVector(vectorMap)
                    ? AtenOperations.BindScaledElement(vectorMap, source.Resolve(), args, source.Output, source.Parts)
                    : AtenOperations.InfersSparseSize(call.Resolve()) ?
                        call.Slots.All(index => index < inputs.Count) && !region.Outputs.Contains(current)
                            ? AtenOperations.SparseConstructor(call.Resolve(), args, call.Arguments,
                                [.. call.Slots.Select(index => (ReadOnlyMemory<byte>)inputs[index].Data)], ct)
                            : throw new NotSupportedException("Inferred sparse dimensions require external inputs.")
                    : call.Name == "_pack_sequence"
                        ? args.Length == 4 && args[0].Type == ScalarType.Float32 &&
                            args[1..].All(static a => a.Type == ScalarType.Int64 && a.Dimensions.Length == 1)
                            ? new AtenBinding(new MatrixResultCopy(), [call.Output], [], args[call.Output])
                            : throw new NotSupportedException("A packed tuple requires all four dense operands.")
                    : AtenOperations.IsPackedSequence(call.Resolve())
                        ? phase == RegionPhase.Inference && call.Slots is [_, var controlPort] && controlPort < inputs.Count
                            ? AtenOperations.BindPackedSequence(call.Resolve(), args, call.Arguments, call.Output,
                                inputs[controlPort].Data, ct)
                            : throw new NotSupportedException("Packed rows require an independently checked axis or mask.")
                    : AtenOperations.IsRagged(call.Resolve())
                        ? AtenOperations.BindBatch(call.Resolve(), preceding >= 0 ? steps[preceding].Operation as RaggedBatch : null,
                            args, call.Arguments)
                    : AtenOperations.SparseInputs(call.Resolve()) > 1
                        ? AtenOperations.BindSparseGroup(call.Resolve(), steps, preceding, args, call.Arguments)
                    : AtenOperations.IsSparseConsumer(call.Resolve()) ?
                        preceding >= 0 && steps[preceding].Operation is SparseMatrix { ProducesRecords: true } producerMatrix
                            ? AtenOperations.BindSparseConsumer(call.Resolve(), producerMatrix, args, call.Arguments, call.Output)
                            : throw new NotSupportedException("A sparse result requires a producer in the same graph.")
                    : AtenOperations.BindCall(call.Resolve(), args, call.Arguments,
                    internalView: !region.Outputs.Contains(current), output: call.Output,
                    listLength: call.Parts, positions: positions);
                if (target.Operation is AttentionResult { Backward: true } && target.Operands.Length < call.Slots.Length)
                {
                    // Dense, deterministic backward calls carry two unused generator words.
                    // Never drop a value produced or observed elsewhere in the graph.
                    for (int i = 0; i < call.Slots.Length; ++i)
                    {
                        if (target.Operands.Contains(i)) continue;
                        if ((uint)call.Slots[i] >= inputs.Count || phase != RegionPhase.Inference)
                            throw new NotSupportedException("Unexpected attention generator state.");
                        (metadataInputs ??= []).Add(call.Slots[i]);
                    }
                }
                if (scratch)
                    AtenOperations.ValidateQuantizedAllocation(source.Resolve(), source.Arguments, source.Slots,
                        target, call.Slots, inputs.Count, specs, data);
                if (!ReferenceEquals(call, source) && AtenOperations.Kind(source.Resolve()) == OperationKind.NumericMask)
                {
                    if (args[0].Type != ScalarType.Float32 || target.Result.Type != ScalarType.Bool)
                        throw new NotSupportedException("A numeric mask requires a private floating-point destination.");
                    target = target with
                    {
                        Operation = new NumericMask(target.Operation.Kind),
                        Result = new TensorSpec(ScalarType.Float32, target.Result.Dimensions.AsSpan())
                    };
                }
                if (target.Operation is TensorBitCast && phase != RegionPhase.Inference)
                    throw new NotSupportedException("A bitwise view cannot participate in automatic differentiation.");
                if (target.Operation is DoubleArithmetic && phase != RegionPhase.Inference)
                    throw new NotSupportedException("FP64 tensor powers are not qualified for automatic differentiation.");
                if (target.Operation is TensorConversion && phase != RegionPhase.Inference &&
                    (args[0].Type != ScalarType.Float32 || target.Result.Type != ScalarType.Float32))
                    throw new NotSupportedException("Differentiation requires floating point conversions.");
                if ((target.Operation is BitTransform || target.Operation is SequencePadding && target.Result.Type == ScalarType.Int64)
                    && phase != RegionPhase.Inference)
                    throw new NotSupportedException("Integer operations do not support gradient execution.");
                if (target.Operation is TensorLiteral or ArithmeticRange or SampledAxis or SignalWindow or DenseFill or TensorExtent or AxisRange or IdentityMatrix or CategoryIndicator &&
                    phase != RegionPhase.Inference)
                    throw new NotSupportedException("Tensor creation requires inference.");
                if (target.Operation is DataSelection selection)
                    CheckSelectionInputs(selection, call, inputs, ct);
                if (target.Operation is DataSelection or IndexReduction or RankedSelection or IndexedPooling or FractionalPooling or
                    CumulativeExtremum or SortedInsertion or MaxUnpooling or TensorQuantile or
                    OrderStatistic or StatisticalReduction or ExtremumValue &&
                    phase != RegionPhase.Inference)
                    throw new NotSupportedException("Ranked, index and statistical reductions are inference-only FX steps.");
                if (phase != RegionPhase.Inference && (target.Operation is ProbabilityLoss or Histogram or CovarianceMatrix or
                    MarginObjective or SegmentReduction or EmbeddingRenorm or
                    TensorSeries { Kind: OperationKind.MaskedScatter, Variant: true } ||
                    target.Operation.Kind is OperationKind.PReluGradient or OperationKind.PReluSlopeGradient or OperationKind.LogSigmoidBuffer))
                    throw new NotSupportedException("No higher-order gradient is registered for this call.");
                if (target.Operation is InactiveDropout && phase != RegionPhase.Inference)
                    throw new NotSupportedException("Only evaluation-mode dropout is supported.");
                if (target.Operation is OrthogonalPolynomial && phase != RegionPhase.Inference)
                    throw new NotSupportedException("Polynomial calls require inference.");
                if (rewrite is { Destination: >= 0 } && !shapes![rewrite.Destination].Matches(target.Result) &&
                    !(source.Name == "fill_diagonal_" && shapes[call.Slots[0]].Matches(target.Result)) &&
                    !(FxPrivateWrites.Terminal(rewrite) && AtenOperations.IsStorageReset(source.Resolve()) &&
                        target.Operation is DataSelection { Kind: OperationKind.Compress } &&
                        shapes[rewrite.Destination].Type == target.Result.Type && target.Result.Dimensions is [1]) &&
                    !(FxPrivateWrites.Terminal(rewrite) && target.Operation is DataSelection &&
                        shapes[rewrite.Destination].Type == target.Result.Type &&
                        shapes[rewrite.Destination].Dimensions.AsSpan().SequenceEqual(target.Result.Dimensions.AsSpan())) &&
                    !(source.Name == "_mkldnn_transpose_" && target.Operation is Transpose &&
                        shapes[rewrite.Destination].Type == target.Result.Type &&
                        shapes[rewrite.Destination].Bytes == target.Result.Bytes) &&
                    !(rewrite.EraseOriginal && source.Name == "_copy_from_and_resize" &&
                        target.Operation.Kind == OperationKind.Identity && shapes[rewrite.Destination].Type == target.Result.Type) &&
                    !(rewrite.EraseOriginal && (AtenOperations.IsShapeWrite(source.Resolve()) || source.Name is "resize" or "resize_as" or "_resize_output") &&
                        shapes[rewrite.Destination].Type == target.Result.Type &&
                        shapes[rewrite.Destination].Bytes == target.Result.Bytes) &&
                    // The number of records can grow from zero to nnz. Prove the logical
                    // shape and private ownership rather than comparing record capacity.
                    !(rewrite.EraseOriginal && AtenOperations.IsCooDestination(source.Resolve()) &&
                        target.Operation is SparseMatrix { Action: SparseAction.Construct, Storage: SparseStorage.Coo } matrix &&
                        steps[rewrite.Destination - inputs.Count].Operation is SparseMatrix { Action: SparseAction.EmptyCoo } seed &&
                        matrix.Rows == seed.Rows && matrix.Columns == seed.Columns))
                    throw new NotSupportedException("An in-place operation cannot resize or retype its destination.");
                if (layoutCall && target.Operation is IndexedPoolAdjoint reversePool)
                    ProvePoolPositions(call, current - (rewrite == null ? 1 : 2), inputs.Count, steps, reversePool);
                if (target.Operation is GatherOperation gather)
                {
                    // Negative indices wrap in ONNX and are invalid in ATen. Only external Int64
                    // buffers are admitted, so check every index before a local or remote run.
                    if (call.Slots[1] >= inputs.Count) throw new NotSupportedException("Dynamic index tensor.");
                    var dims = args[0].Dimensions;
                    int axis = checked((int)(gather.Axis < 0 ? gather.Axis + dims.Length : gather.Axis));
                    long bound = dims[axis];
                    foreach (long index in MemoryMarshal.Cast<byte, long>(inputs[call.Slots[1]].Data))
                        if ((ulong)index >= (ulong)bound) throw new InvalidDataException("ATen index outside its source dimension.");
                }
                if (target.Operation is IndexedOperation { CoordinateColumns: > 0 } &&
                    phase != RegionPhase.Inference)
                    throw new NotSupportedException("Advanced indexing has no delegated derivative.");
                if (call.Name is "view" or "view_copy" or "view_as" or "resize" or "resize_as" && strided.Contains(call.Slots[0]))
                    throw new NotSupportedException("A view requires a proven contiguous input.");
                // Only input tensors have a checked C-contiguous layout at the Python boundary.
                // An intermediate can preserve a transposed stride even after an elementwise op.
                if (call.Name is "as_strided" or "as_strided_copy" or "as_strided_scatter" or "_reshape_alias" or
                    "_reshape_alias_copy" or "_unsafe_view" or "view_as_complex" or "view_as_complex_copy" &&
                    call.Slots[0] >= inputs.Count)
                    throw new NotSupportedException("Explicit stride views require a checked dense input.");
                if (AtenOperations.IsSpatialKernel(source.Resolve()) && phase != RegionPhase.Inference)
                    throw new NotSupportedException("Explicit spatial kernels cannot request implicit differentiation.");
                if (target.Operation is GradientScale scaleState)
                {
                    if (phase != RegionPhase.Inference || call.Slots.Any(strided.Contains))
                        throw new NotSupportedException("Gradient scaling requires explicit dense inference steps.");
                    if (scaleState.Stage is GradientScaleStage.Adjust or GradientScaleStage.Counter)
                    {
                        int tracker = call.Slots[1];
                        if (tracker >= inputs.Count || inputs[tracker].Data.Length != sizeof(int) ||
                            (uint)BitConverter.ToInt32(inputs[tracker].Data) >= scaleState.Interval)
                            throw new InvalidDataException("A growth tracker must be an admitted scalar inside its update interval.");
                    }
                }
                if (target.Operation is OptimizerProjection opt)
                {
                    if (phase != RegionPhase.Inference || call.Slots.Any(strided.Contains))
                        throw new NotSupportedException("Optimizer projections require explicit dense inference steps.");
                    if (opt.Family != OptimizerFamily.Sgd) CheckScalar(opt.Parameters - 1, true);
                    if (opt.TensorRate) CheckScalar(opt.Parameters, false);

                    void CheckScalar(int index, bool counter)
                    {
                        int slot = call.Slots[index];
                        if ((uint)slot >= inputs.Count || inputs[slot].Data.Length != sizeof(float))
                            throw new NotSupportedException("Optimizer counters and rates must be known before transfer.");
                        float value = BitConverter.ToSingle(inputs[slot].Data);
                        if (!float.IsFinite(value) || value < 0 ||
                            counter && (value < 1 || value > 16777216 || float.Truncate(value) != value))
                            throw new InvalidDataException("Invalid optimizer step counter or rate.");
                    }
                }
                if (target.Operation is BatchStage { Function: BatchFunction.GatherWeighted or BatchFunction.ApplyGradient } stage)
                {
                    int countSlot = call.Slots[^1];
                    if (countSlot >= inputs.Count)
                        throw new NotSupportedException("The effective batch size must be known before transfer.");
                    var rawCounts = inputs[countSlot].Data;
                    long totalCount = 0;
                    if (stage.Function == BatchFunction.GatherWeighted)
                    {
                        foreach (float size in MemoryMarshal.Cast<byte, float>(rawCounts))
                        {
                            if (!(size >= 1 && size <= 16777216) || size != MathF.Truncate(size))
                                throw new InvalidDataException("Invalid batch statistics shard size.");
                            totalCount += (int)size;
                        }
                    }
                    else
                    {
                        foreach (int size in MemoryMarshal.Cast<byte, int>(rawCounts))
                        {
                            if (size <= 0) throw new InvalidDataException("Invalid batch gradient shard size.");
                            totalCount += size;
                        }
                    }
                    if (totalCount > 16777216)
                        throw new NotSupportedException("Summed batch size exceeds exact FP32 integers.");
                }
                if (target.Operation is RecurrentLayer { HalfWeights: true } && phase != RegionPhase.Inference)
                    throw new NotSupportedException("Packed FP16 recurrent layers are inference-only.");
                if (target.Operation is SpecialArithmetic or TensorSeries or FloatDecomposition or TensorRepeats or
                    CtcAlignment or RecurrentCellStep or BatchStage or
                    FiniteDifference or ScaledAddition { ScaleCount: > 0 } &&
                    phase != RegionPhase.Inference)
                    throw new NotSupportedException("Explicit numerical kernels require inference.");
                if (call.Name == "_new_zeros_with_same_feature_meta" && call.Slots[1] >= inputs.Count)
                    throw new NotSupportedException("A fresh feature allocation requires checked dense metadata.");
                if ((target.Operation is SequenceAssembly or ChunkConcatenation or CombinationRows ||
                    call.Name is "_reshape_from_tensor" or "_new_zeros_with_same_feature_meta" ||
                    call is { Name: "narrow", Overload: "Tensor" }) &&
                    phase != RegionPhase.Inference)
                    throw new NotSupportedException("Tensor-list assemblies require inference.");
                if (AtenOperations.IsListView(call.Resolve()) && phase != RegionPhase.Inference)
                    throw new NotSupportedException("Tensor-list views require inference.");
                if (target.Operation.Kind is OperationKind.Transpose or OperationKind.Expand or OperationKind.MeshGrid ||
                    AtenOperations.IsListView(call.Resolve()) &&
                    strided.Contains(call.Slots[call.Name == "unflatten_dense_tensors" ? 0 : call.Output]) ||
                    target.Operation is QuarterTurn { SwapsAxes: true } && rewrite == null ||
                    target.Operation is SliceOperation or MatrixDiagonal or SlidingWindow && AtenOperations.MayAliasInput(call.Resolve()) ||
                    (target.Operation is ShapeTransform or TensorConversion or InactiveDropout ||
                        target.Operation.Kind == OperationKind.ExpandLike) &&
                        strided.Contains(call.Slots[0])) strided.Add(current);
                var literals = Array.ConvertAll(target.Constants, c => Constant(c.Type, c.Bytes, c.VectorLength));
                // Retain the original overload even when binding lowered a tensor list or a
                // private mutation to a pure operation with a different signature.
                var origin = source.MapSource ?? source.Resolve();
                steps.Add(new(target.Operation, [.. target.Operands.Select(i =>
                    i < call.Slots.Length ? call.Slots[i] : literals[i - call.Slots.Length])])
                {
                    SourceIndex = steps.Count,
                    Contract = OperationCatalog.Standard.Aten(LibrarySchemas.Standard.TorchVersion,
                        $"aten.{origin.Name}.{origin.Overload}") ?? throw new InvalidDataException("Unknown source overload.")
                });
                shapes!.Add(target.Result);
                continue;
            }
            int left = step.Input;
            if (blocked != null && (blocked.Contains(left) || step.Other is { } operandSlot && blocked.Contains(operandSlot)))
                throw new NotSupportedException("A blocked value must be converted to a dense tensor.");
            if (step.Op == FxOp.Transpose2D) strided.Add(current);
            int? right = step.Other;
            if (!step.IsAxis && step.Scalar is float literal)
                right = Constant(ScalarType.Float32, BitConverter.GetBytes(literal));
            steps.Add(step.Op switch
            {
                FxOp.Sum or FxOp.Mean or FxOp.Max or FxOp.Min or FxOp.Product =>
                    new(TorchOperations.Reduce(Names[step.Op], [], false), [left]),
                FxOp.SumAxis or FxOp.MeanAxis or FxOp.SumAxisKeep => new(TorchOperations.Reduce(
                    step.Op == FxOp.MeanAxis ? "mean" : "sum", [(long)step.Scalar!.Value], step.Op == FxOp.SumAxisKeep), [left]),
                FxOp.Softmax or FxOp.LogSoftmax =>
                    new(TorchOperations.OnAxis(Names[step.Op], (long)step.Scalar!.Value), [left]),
                FxOp.Square => new(TorchOperations.Tensor("mul", 2), [left, left]),
                FxOp.Transpose2D => new(new Transpose([1, 0]), [left]),
                _ when right.HasValue => new(TorchOperations.Tensor(Names[step.Op], 2), [left, right.Value]),
                _ => new(TorchOperations.Tensor(Names[step.Op], 1), [left])
            });
            if (shapes != null)
            {
                var added = steps[^1];
                shapes.Add(RegionShapes.Infer(added.Operation,
                    added.Inputs.Select(i => i < 0 ? specs[~i] : shapes[i]).ToArray()));
            }
        }
        if (nextWord != region.InputCount) throw new InvalidDataException("Unconsumed distribution words.");
        // Literal constants have temporary negative slots, so later discoveries never
        // invalidate earlier SSA references. Assign physical indices exactly once.
        if (specs.Count != inputs.Count)
            for (int i = 0; i < steps.Count; ++i)
                steps[i] = steps[i] with { Inputs = [.. steps[i].Inputs.Select(s => s < 0 ? ~s : Slot(s))] };
        int[] returns = region.Outputs.Select(Slot).ToArray();
        if (returns.Any(i => i >= data.Count && region.Steps[i - data.Count].Op == FxOp.Transpose2D))
            throw new NotSupportedException("A view cannot escape the FX region.");
        FxPrivateWrites.Compact(privateWrites, inputs.Count, specs.Count, steps, returns, ct, fused);
        if (maskedCoordinates != 0)
            steps = MaskedCoordinates.Lower(specs.Count, steps, returns, maskedCoordinates, ct);
        int inputCount = CompactArguments(metadataInputs, inputs.Count, specs, data, steps, returns);
        var roles = specs.Count == inputCount ? null : Enumerable.Range(0, specs.Count)
            .Select(i => i < inputCount ? ValueRole.Input : ValueRole.Constant).ToArray();
        Program = new(specs, steps, returns.Distinct().ToArray(), maxBytes, ct, roles) { Phase = phase };
        // Validate the same external index buffers in the isolated worker and
        // in the broker, before a plan can be sent to a different executor.
        Program.ValidateIndexedInputs(data, ct);
        Outputs = Array.AsReadOnly(returns);
        Data = data.AsReadOnly();

        int Constant(ScalarType type, byte[] bytes, int vectorLength = 0)
        {
            if (vectorLength != 0)
            {
                if (type == ScalarType.Bool && vectorLength == 1 && bytes is [0])
                {
                    specs.Add(new(type, [1]));
                    data.Add(bytes);
                    return ~(data.Count - 1);
                }
                if (vectorLength is < 1 or > 32 || type is not (ScalarType.Float32 or ScalarType.Int32) ||
                    bytes.Length != vectorLength * sizeof(int)) throw new InvalidDataException("Invalid constant vector.");
                specs.Add(new(type, [vectorLength]));
                data.Add(bytes);
                return ~(data.Count - 1);
            }
            long value = type switch
            {
                ScalarType.Bool => bytes[0],
                ScalarType.Int32 or ScalarType.Float32 => BitConverter.ToInt32(bytes),
                ScalarType.Int64 => BitConverter.ToInt64(bytes),
                _ => throw new InvalidDataException("Invalid FX literal.")
            };
            var key = (type, value);
            if (constants.TryGetValue(key, out int index)) return ~index;
            constants.Add(key, data.Count);
            specs.Add(new(type, []));
            data.Add(bytes);
            return ~(data.Count - 1);
        }

        int Slot(int logical)
        {
            if ((uint)logical >= inputs.Count + steps.Count) throw new InvalidDataException("Unknown FX slot.");
            return logical < inputs.Count ? logical : checked(logical + specs.Count - inputs.Count);
        }
    }

    // An index carries an exclusive upper bound. An explicit full-width integer value
    // returns null. An unknown origin remains forbidden (zero).
    private long? IndexLimit(int slot)
    {
        while (slot >= Program.InputCount)
        {
            var step = Program.Steps[slot - Program.InputCount];
            int operand = step.Inputs[0];
            if (step.Operation is BitTransform or SequencePadding or TensorLiteral or ArithmeticRange or DenseFill or IdentityMatrix) return null;
            if (step.Operation is GradientScale { Stage: GradientScaleStage.Counter } tracker) return tracker.Interval;
            // The out form writes the scale alone. Its second projection preserves
            // the exact counter validated by the preceding adjustment.
            if (step.Operation.Kind == OperationKind.Identity && operand < Program.InputCount &&
                step.Contract?.Schema is { Name: "_amp_update_scale", Overload: "out" } &&
                slot > Program.InputCount && Program.Steps[slot - Program.InputCount - 1] is
                { Operation: GradientScale { Stage: GradientScaleStage.Adjust } adjust, Inputs: [_, var counter, _] } &&
                counter == operand) return adjust.Interval;
            if (step.Operation is TensorExtent) return (long)int.MaxValue + 1;
            if (step.Operation is FloatDecomposition { Exponent: true }) return null;
            if (step.Operation is TensorBitCast { Target: ScalarType.Int32 }) return null;
            if (step.Operation is TensorOperation { Kind: OperationKind.Add or OperationKind.Sub or OperationKind.Mul } &&
                Program.Values[slot].Type is ScalarType.Int32 or ScalarType.Int64) return null;
            if (step.Operation is TensorOperation { Kind: OperationKind.Identity } && Program.Values[slot].Type == ScalarType.Int32 &&
                step.Contract?.Schema?.Name is "_test_optional_intlist" or "_test_optional_filled_intlist") return null;
            if (step.Operation is SobolSequence) return SobolSequence.Scale;
            if (step.Operation is SampleTransform { Law: SampleLaw.Integer or SampleLaw.Permutation or SampleLaw.Multinomial }) return null;
            if (step.Operation is SpecialArithmetic { Kind: OperationKind.Gcd or OperationKind.Lcm }) return null;
            // NonZeroStatic has per-axis bounds and a user-defined whole-row sentinel.
            if (step.Operation is TensorSeries { Kind: OperationKind.NonZeroStatic }) return null;
            if (step.Operation is DataSelection) return null; // Per-projection checks in ValidateSelections.
            if (step.Operation is Histogram { Method: HistogramMethod.Counts })
                return Program.Values[operand].Bytes / sizeof(long) + 1;
            if (step.Operation is QuantizedTensorOperation { Function: AffineFunction.ChannelZeroPoints or AffineFunction.RowOffsets }) return null;
            if (step.Operation is MovingQuantization { Projection: 5 }) return null;
            if (step.Operation is SparseIndexTransform) return (long)int.MaxValue + 1;
            if (step.Operation is SparseMatrix { IsIndexField: true }) return (long)int.MaxValue + 1;
            if (step.Operation is MatrixResultCopy && step.Contract?.Schema?.Name == "_pack_sequence") return null;
            if (step.Operation is PackedSequence { Metadata: true }) return null; // Exact reconstruction below.
            if (step.Operation is RaggedBatch { IntegerMetadata: true } batch)
                return (long)batch.Capacity + 1;
            if (step.Operation is TensorRepeats { Indices: true }) return Program.Values[operand].Bytes / sizeof(long);
            if (step.Operation is TensorSeries { Kind: OperationKind.CountNonZero })
                return Program.Values[operand].Bytes / sizeof(float) / (Program.Values[slot].Bytes / sizeof(long)) + 1L;
            if (step.Operation is MatrixRoutine matrix)
            {
                if (matrix.Structured || matrix.Function is MatrixFunction.IntegerProduct or MatrixFunction.TruncateToInt32) return null;
                var dimensions = Program.Values[operand].Dimensions;
                return (matrix.Function is MatrixFunction.Rank or MatrixFunction.LeastSquares
                    ? Math.Min(dimensions[^1], dimensions[^2]) : dimensions[^2]) + 1;
            }
            if (step.Operation is AxisRange) return Program.Values[slot].Dimensions[0];
            if (step.Operation is CategoryIndicator { Policy: LabelPolicy.Strict }) return 2;
            if (step.Operation is EmbeddingBag { Projection: > 0 } bag)
            {
                long tokens = Program.Values[step.Inputs[1]].Dimensions[0];
                long bags = Program.Values[step.Inputs[2]].Dimensions[0] - (bag.IncludeLastOffset ? 1 : 0);
                return bag.Projection == 1 ? bags : tokens + 1;
            }
            if (step.Operation is OrderStatistic { Indices: true } statistic)
                return new OrderStatisticLayout(statistic, Program.Values[operand]).Width;
            if (step.Operation is SortedInsertion) return Program.Values[operand].Dimensions[^1] + 1;
            if (step.Operation is CumulativeExtremum { Indices: true } prefixScan)
            {
                var plane = Program.Values[operand].Dimensions;
                return plane[prefixScan.Dimension(plane.Length)];
            }
            int poolRank = step.Operation switch
            {
                IndexedPooling { Indices: true } pool => pool.SpatialRank,
                FractionalPooling { Indices: true } sampled => sampled.SpatialRank,
                _ => 0
            };
            if (poolRank != 0)
            {
                var plane = Program.Values[operand].Dimensions;
                long volume = 1;
                for (int d = 1; d <= poolRank; ++d) volume *= plane[^d];
                return volume;
            }
            if (step.Operation is RankedSelection { Indices: true } ranking)
            {
                var dimensions = Program.Values[operand].Dimensions;
                return dimensions[ranking.Dimension(dimensions.Length)];
            }
            if (step.Operation is IndexReduction reduction)
            {
                var source = Program.Values[operand];
                int rank = source.Dimensions.Length;
                if (rank == 0) return 1;
                if (reduction.Axis is not long axis) return source.Bytes / sizeof(float);
                return source.Dimensions[checked((int)(axis < 0 ? axis + rank : axis))];
            }
            if (step.Operation is TensorConversion)
            {
                if (Program.Values[operand].Type == ScalarType.Bool) return 2;
                if (Program.Values[operand].Type != ScalarType.Int64) break;
            }
            else if (step.Operation.Kind != OperationKind.Identity) break;
            slot = operand;
        }
        return 0;
    }

    private static void ValidatePermutation(ReadOnlySpan<long> indices)
    {
        if (indices.Length is < 1 or > SampleTransform.MaximumPermutation)
            throw new InvalidDataException("Invalid permutation length.");
        Span<byte> seen = stackalloc byte[SampleTransform.MaximumPermutation];
        seen.Clear();
        foreach (long index in indices)
        {
            if ((ulong)index >= (ulong)indices.Length || seen[(int)index] != 0)
                throw new InvalidDataException("Duplicate or invalid permutation index.");
            seen[(int)index] = 1;
        }
    }

    private void ValidateCoordinates(int slot, ReadOnlySpan<long> indices)
    {
        while (slot >= Program.InputCount)
        {
            var step = Program.Steps[slot - Program.InputCount];
            if (step.Operation is SampleTransform { Law: SampleLaw.Multinomial })
            {
                long count = Program.Values[step.Inputs[0]].Dimensions[^1];
                if (indices.ContainsAnyExceptInRange(0L,count-1))
                    throw new InvalidDataException("Draw outside the available categories.");
                return;
            }
            if (step.Operation is SampleTransform { Law: SampleLaw.Permutation })
            {
                ValidatePermutation(indices);
                return;
            }
            if (step.Operation is SampleTransform { Law: SampleLaw.Integer } draw)
            {
                foreach (long value in indices)
                    if (value < (long)draw.First || value >= (long)draw.Second)
                        throw new InvalidDataException("Draw outside the requested integer interval.");
                return;
            }
            if (step.Operation is SparseMatrix { IsIndexField: true } field)
            {
                var producer = Program.Steps[step.Inputs[0] - Program.InputCount];
                int port = producer.Inputs[field.FieldPort];
                if ((uint)port >= Data.Count || !MemoryMarshal.AsBytes(indices).SequenceEqual(Data[port]))
                    throw new InvalidDataException("A sparse coordinate differs from the original indices.");
                return;
            }
            if (step.Operation is MatrixResultCopy && step.Contract?.Schema?.Name == "_pack_sequence")
            {
                int port = step.Inputs[0];
                if ((uint)port >= Data.Count || !MemoryMarshal.AsBytes(indices).SequenceEqual(Data[port]))
                    throw new InvalidDataException("A packed order or size differs from the original projection.");
                return;
            }
            if (step.Operation is PackedSequence { Metadata: true } sequence)
            {
                PackedRows.CheckMetadata(sequence, Data[step.Inputs[1]], indices);
                return;
            }
            if (step.Operation is RaggedBatch { IntegerMetadata: true } batch)
            {
                ValidateBatchMetadata(batch, step.Inputs[0], indices);
                return;
            }
            if (step.Operation is TensorSeries { Kind: OperationKind.NonZeroStatic } series)
            {
                var shape = Program.Values[step.Inputs[0]].Dimensions;
                for (int i = 0; i < indices.Length; i += shape.Length)
                {
                    bool valid = true, padding = true;
                    for (int d = 0; d < shape.Length; ++d)
                    {
                        valid &= (ulong)indices[i + d] < (ulong)shape[d];
                        padding &= indices[i + d] == series.Fill;
                    }
                    if (!valid && !padding)
                        throw new InvalidDataException("A static coordinate is out of bounds or partially padded.");
                }
                return;
            }
            if (step.Operation.Kind != OperationKind.Identity && step.Operation is not TensorConversion ||
                Program.Values[step.Inputs[0]].Type != ScalarType.Int64) return;
            slot = step.Inputs[0];
        }
    }

    public void ValidateOutputs(IReadOnlyList<FxTensor> tensors)
    {
        if (tensors.Count != Outputs.Count) throw new InvalidDataException("Invalid FX output count.");
        int remaining = FxTensor.MaximumBytes;
        for (int i = 0; i < tensors.Count; i++)
        {
            var tensor = tensors[i];
            var spec = Program.Values[Outputs[i]];
            if (spec.VariableAxis.HasValue) tensor.ValidateResult();
            else tensor.Validate();
            if (spec.VariableAxis.HasValue && Program.Steps[Outputs[i] - Program.InputCount].Contract?.Schema is { } source &&
                AtenOperations.IsStorageReset(source) && tensor.Shape is not [0])
                throw new InvalidDataException("A storage reset must return zero elements.");
            if (tensor.Type != FxTensor.ResultType(spec) || tensor.ChannelAxis != spec.ChannelAxis ||
                spec.Dimensions.Length != tensor.Shape.Length || (remaining -= tensor.Data.Length) < 0)
                throw new InvalidDataException("Incorrect FX response.");
            for (int d = 0; d < tensor.Shape.Length; ++d)
                if (d == spec.VariableAxis ? (ulong)tensor.Shape[d] > (ulong)spec.Dimensions[d] :
                    spec.Dimensions[d] != tensor.Shape[d])
                    throw new InvalidDataException("Incorrect FX dimensions.");
            int origin = Outputs[i];
            if (origin >= Program.InputCount && Program.Steps[origin - Program.InputCount] is { Operation: MatrixResultCopy } copy)
                origin = copy.Inputs[0];
            if (tensor.Type is FxElementType.Int64 or FxElementType.Float64 && origin >= Program.InputCount &&
                Program.Steps[origin - Program.InputCount].Operation is QuantizedTensorOperation metadata)
            {
                if (tensor.Type == FxElementType.Float64)
                    foreach (double scale in MemoryMarshal.Cast<byte, double>(tensor.Data))
                        _ = new AffineParameters(scale, 0, metadata.Signed);
                else
                    foreach (long zero in MemoryMarshal.Cast<byte, long>(tensor.Data))
                        _ = new AffineParameters(1, zero, metadata.Signed);
            }
            if (tensor.Type == FxElementType.Int64)
            {
                ValidateCoordinates(Outputs[i], MemoryMarshal.Cast<byte, long>(tensor.Data));
                if (IndexLimit(Outputs[i]) is not long limit) continue;
                foreach (long index in MemoryMarshal.Cast<byte, long>(tensor.Data))
                    if ((ulong)index >= (ulong)limit)
                        throw new InvalidDataException("FX result index is outside the reduction extent.");
            }
            if (tensor.Type == FxElementType.Int32 && origin >= Program.InputCount &&
                Program.Steps[origin - Program.InputCount].Operation is FloatDecomposition { Exponent: true })
                foreach (int power in MemoryMarshal.Cast<byte, int>(tensor.Data))
                    if (power is < -148 or > 128) throw new InvalidDataException("Invalid binary32 exponent.");
            if (tensor.Type == FxElementType.Int32 && IndexLimit(origin) is long interval)
            {
                int scaleOrigin = origin;
                while (scaleOrigin >= Program.InputCount &&
                    Program.Steps[scaleOrigin - Program.InputCount] is { Operation.Kind: OperationKind.Identity } identity)
                    scaleOrigin = identity.Inputs[0];
                if (scaleOrigin < Program.InputCount && !tensor.Data.AsSpan().SequenceEqual(Data[scaleOrigin]))
                    throw new InvalidDataException("A read-only growth tracker was modified.");
                if (scaleOrigin >= Program.InputCount && Program.Steps[scaleOrigin - Program.InputCount].Operation is
                    GradientScale { Stage: GradientScaleStage.Counter } && (uint)BitConverter.ToInt32(tensor.Data) >= interval)
                    throw new InvalidDataException("Returned growth tracker exceeds the interval.");
            }
            if (tensor.Type == FxElementType.Int32 && origin >= Program.InputCount &&
                Program.Steps[origin - Program.InputCount].Operation is SparseIndexTransform)
                foreach (int index in MemoryMarshal.Cast<byte, int>(tensor.Data))
                    if (index < 0) throw new InvalidDataException("A sparse coordinate is negative.");
            if (tensor.Type == FxElementType.Int32 && origin >= Program.InputCount &&
                Program.Steps[origin - Program.InputCount].Operation is MovingQuantization { Projection: 5 } observer)
                foreach (int zeroPoint in MemoryMarshal.Cast<byte, int>(tensor.Data))
                    if (zeroPoint < observer.Minimum || zeroPoint > observer.Maximum)
                        throw new InvalidDataException("A quantization zero point is outside the configured range.");
            if (tensor.Type == FxElementType.Int32 && origin >= Program.InputCount &&
                Program.Steps[origin - Program.InputCount].Operation is MatrixRoutine matrix &&
                IndexLimit(origin) is long upper)
            {
                bool pivots = (matrix.Function, matrix.Projection) is (MatrixFunction.LuFactor, 1)
                    or (MatrixFunction.Solve, 3) or (MatrixFunction.Determinant, 2) or (MatrixFunction.LogDeterminant, 3);
                int position = 0;
                if (matrix is { Function: MatrixFunction.LdlFactor, Projection: 1 })
                {
                    var entries = MemoryMarshal.Cast<byte, int>(tensor.Data);
                    for (int p = 0; p < entries.Length; ++p)
                    {
                        int pivot = entries[p];
                        long column = p % spec.Dimensions[^1];
                        if (pivot < 0 && (++column >= upper - 1 || ++p >= entries.Length || entries[p] != pivot) ||
                            Math.Abs((long)pivot) <= column || Math.Abs((long)pivot) >= upper)
                            throw new InvalidDataException("Invalid LDL pivot block.");
                    }
                    continue;
                }
                foreach (int index in MemoryMarshal.Cast<byte, int>(tensor.Data))
                {
                    if ((uint)index >= (ulong)upper || pivots && index <= position % spec.Dimensions[^1])
                        throw new InvalidDataException("Invalid matrix status or pivot index.");
                    ++position;
                }
            }
        }
        if (Program.HasVariableOutputs) ValidateSelections(tensors);
    }
}
