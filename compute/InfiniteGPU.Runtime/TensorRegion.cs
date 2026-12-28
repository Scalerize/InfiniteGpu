using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public enum RegionPhase { Inference, Forward, Backward }

public sealed class TensorSpec
{
    public ScalarType Type { get; }
    public ImmutableArray<long> Dimensions { get; }
    public int Bytes { get; }
    /// <summary>For terminal selections only, this axis is an inclusive upper bound. Zero results are valid.</summary>
    public int? VariableAxis { get; }
    public bool IsAffineQuantized { get; }
    internal bool IsLowPrecisionFloat => Type is ScalarType.Float16 or ScalarType.BFloat16 or ScalarType.Float8E4M3FN;
    public int? ChannelAxis { get; }
    public int ParameterCount => ChannelAxis is int axis ? (int)Dimensions[axis] : IsAffineQuantized ? 1 : 0;
    public int ParameterBytes => ParameterCount * AffineParameters.PrefixBytes;

    public TensorSpec(ScalarType type, ReadOnlySpan<long> dimensions) : this(type, dimensions, false) { }

    public TensorSpec(ScalarType type, ReadOnlySpan<long> dimensions, bool affineQuantized, int? channelAxis = null)
        : this(type, dimensions, affineQuantized, channelAxis, null) { }

    internal static TensorSpec Selection(ScalarType type, ReadOnlySpan<long> maximum, int axis) =>
        new(type, maximum, false, null, axis);

    private TensorSpec(ScalarType type, ReadOnlySpan<long> dimensions, bool affineQuantized, int? channelAxis,
        int? variableAxis)
    {
        if (dimensions.Length > 32) throw new InvalidDataException("Rank exceeds the portable limit.");
        if (variableAxis is int selected && (uint)selected >= (uint)dimensions.Length)
            throw new InvalidDataException("Invalid selection axis.");
        if (affineQuantized && (dimensions.Length > 8 || type is not (ScalarType.Int8 or ScalarType.UInt8)) ||
            channelAxis is int axisIndex && (!affineQuantized || (uint)axisIndex >= (uint)dimensions.Length) ||
            type is ScalarType.Float64 or ScalarType.Float16 or ScalarType.BFloat16 or ScalarType.Float8E4M3FN && dimensions.Length > 8)
            throw new InvalidDataException("Unsupported affine tensor layout.");
        if (type == ScalarType.Int16 && dimensions is not [> 0, 2, > 0])
            throw new InvalidDataException("Expected a CUTLASS metadata panel.");
        long bytes = type switch
        {
            ScalarType.Float32 or ScalarType.Int32 => 4,
            ScalarType.Float16 or ScalarType.BFloat16 or ScalarType.Int16 => 2,
            ScalarType.Float8E4M3FN => 1,
            ScalarType.Int64 or ScalarType.UInt64 or ScalarType.Complex64 or ScalarType.Float64 => 8,
            ScalarType.Bool or ScalarType.Int8 or ScalarType.UInt8 => 1,
            _ => throw new NotSupportedException("Unsupported region element type.")
        };
        for (int i = 0; i < dimensions.Length; ++i)
        {
            long axis = dimensions[i];
            if (i == variableAxis && axis == 0) continue;
            if (axis < 1 || axis > int.MaxValue / bytes)
                throw new InvalidDataException("Expected a bounded, nonempty tensor.");
            bytes *= axis;
        }
        VariableAxis = variableAxis;
        if (variableAxis is int empty && dimensions[empty] == 0) bytes = 0;
        if (affineQuantized &&
            (bytes += AffineParameters.PrefixBytes * (channelAxis is int channel ? dimensions[channel] : 1L)) > int.MaxValue)
            throw new InvalidDataException("Affine tensor metadata exceeds the byte limit.");
        IsAffineQuantized = affineQuantized;
        ChannelAxis = channelAxis;
        Bytes = (int)bytes;
        Dimensions = [.. dimensions];
        Type = type;
    }

    public bool Matches(TensorSpec other) => other.Type == Type && other.VariableAxis == VariableAxis &&
        other.IsAffineQuantized == IsAffineQuantized &&
        ChannelAxis == other.ChannelAxis && Dimensions.AsSpan().SequenceEqual(other.Dimensions.AsSpan());

    /// <summary>Check the native output before allocating a host buffer. Never infer shape from byte length.</summary>
    public int CheckedBytes(ScalarType type, ReadOnlySpan<long> actual)
    {
        if (type != Type || actual.Length != Dimensions.Length)
            throw new InvalidDataException("Unexpected output type or rank.");
        for (int i = 0; i < actual.Length; ++i)
            if (i == VariableAxis ? (ulong)actual[i] > (ulong)Dimensions[i] : actual[i] != Dimensions[i])
                throw new InvalidDataException("Output exceeds its declared shape.");
        return VariableAxis is int axis && Dimensions[axis] != 0
            ? checked((int)(Bytes / Dimensions[axis] * actual[axis])) : Bytes;
    }

    /// <summary>ORT stores each complex scalar as two adjacent real FP32 lanes, without a buffer copy.
    /// The logical type and dimensions remain in the checked program and on the FX pipe.</summary>
    public TensorSpec PhysicalPort() => IsAffineQuantized ? new TensorSpec(ScalarType.UInt8, [Bytes]) :
        Type == ScalarType.Float8E4M3FN ? new TensorSpec(ScalarType.UInt8, Dimensions.AsSpan()) :
        Type is ScalarType.Float16 or ScalarType.BFloat16 or ScalarType.Int16 ? new TensorSpec(ScalarType.UInt8, [.. Dimensions, 2L]) :
        Type == ScalarType.Float64 ? new TensorSpec(ScalarType.UInt8, [.. Dimensions, (long)sizeof(double)]) :
        Type == ScalarType.Complex64 ? new TensorSpec(ScalarType.Float32, [.. Dimensions, 2L]) : this;
}

public sealed record RegionStep(PortableOperation Operation, ImmutableArray<int> Inputs)
{
    public int SourceIndex { get; init; } = -1;
    public OperationContract? Contract { get; init; }
    internal bool IsIntermediate { get; init; }
}

/// <summary>Single-assignment region. Value indices start with the inputs, followed by one result per step.</summary>
public sealed partial class TensorRegion
{
    // A session can contain many regions. These bounds protect a single graph and
    // are shared by importers, the IPC reader and the runtime before any allocation.
    public const int MaximumInputs = 4096;
    public const int MaximumSteps = 4096;
    public const int MaximumOutputs = 1024;

    public static bool ValidSize(int inputs, int steps, int outputs) =>
        inputs is >= 1 and <= MaximumInputs && steps is >= 1 and <= MaximumSteps &&
        outputs is >= 1 and <= MaximumOutputs;

    public RegionPhase Phase
    {
        get;
        init
        {
            if (!Enum.IsDefined(value)) throw new InvalidDataException("Unknown execution phase.");
            if (value != RegionPhase.Inference && Values.Any(static item => item.IsLowPrecisionFloat))
                throw new NotSupportedException("Low precision matrix ports are inference-only.");
            field = value;
        }
    }
    public int InputCount { get; }
    public ImmutableArray<ValueRole> InputRoles { get; }
    public ImmutableArray<TensorSpec> Values { get; }
    public ImmutableArray<RegionStep> Steps { get; }
    public ImmutableArray<int> Outputs { get; }
    private bool _reachabilityChecked;

    /// <summary>Only operands that contribute to a requested output can cross a worker boundary.</summary>
    public void ValidateReachability() => ValidateReachability(0);

    // A Loop body must declare the iteration number and condition even when its
    // calculation ignores them. Never exempt a capture or cache a relaxed check.
    internal void ValidateReachability(int implicitInputs)
    {
        if ((uint)implicitInputs > InputCount) throw new InvalidDataException("Invalid control flow inputs.");
        if (Volatile.Read(ref _reachabilityChecked)) return;
        Span<bool> live = Values.Length <= 256 ? stackalloc bool[Values.Length] : new bool[Values.Length];
        live.Clear();
        foreach (int id in Outputs) live[id] = true;
        for (int i = Steps.Length - 1; i >= 0; --i)
        {
            if (!live[InputCount + i]) throw new InvalidDataException("Disconnected region step.");
            foreach (int id in Steps[i].Inputs) live[id] = true;
        }
        if (live[implicitInputs..InputCount].Contains(false)) throw new InvalidDataException("Unreferenced region input.");
        if (implicitInputs == 0) Volatile.Write(ref _reachabilityChecked, true);
    }

    public long TensorBytes { get; }
    public long TensorBudget { get; }
    public long RecurrentScratch { get; }
    public long IndexExpansionBytes { get; }
    public bool RequiresManaged { get; }
    public bool HasRandomDraws { get; }
    public bool HasVariableOutputs { get; }

    // Adjacent projections of a pair must stay together, even across a placement boundary.
    // The single-result slots let downstream operators consume either output independently.
    public bool IsPairedIndex(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is RankedSelection { Indices: true } indices &&
        Steps[step - 1].Operation is RankedSelection { Indices: false } values &&
        !Steps[step].Inputs.IsDefaultOrEmpty && Steps[step].Inputs[0] == Steps[step - 1].Inputs[0] &&
        values.IndexResult() == indices;

    // Keep an adjacent reduction and its second projection together when the
    // input, axis list and all the reduction parameters are identical.
    public bool IsPairedMean(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is StatisticalReduction { ReturnMean: true } mean &&
        Steps[step - 1].Operation is StatisticalReduction { ReturnMean: false } spread &&
        mean.Kind == spread.Kind && mean.KeepDimensions == spread.KeepDimensions &&
        mean.Correction == spread.Correction && mean.Axes.AsSpan().SequenceEqual(spread.Axes.AsSpan()) &&
        !Steps[step].Inputs.IsDefaultOrEmpty && Steps[step].Inputs[0] == Steps[step - 1].Inputs[0];

    public bool SharesBag(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is EmbeddingBag current &&
        Steps[step - 1].Operation is EmbeddingBag previous &&
        current.Follows(previous) && Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    public bool SharesOrder(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is OrderStatistic indices &&
        Steps[step - 1].Operation is OrderStatistic values &&
        indices.Follows(values) && Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    public bool SharesPrefix(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is CumulativeExtremum indices &&
        Steps[step - 1].Operation is CumulativeExtremum values &&
        indices.Follows(values) && Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    public bool SharesIndexedPool(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan()) &&
        (Steps[step].Operation is IndexedPooling indices && Steps[step - 1].Operation is IndexedPooling values &&
         indices.Follows(values) || Steps[step].Operation is FractionalPooling sampled &&
         Steps[step - 1].Operation is FractionalPooling samples && sampled.Follows(samples));

    public bool IsPairedExtremum(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is IndexReduction index &&
        Steps[step - 1].Operation is ExtremumValue { BothValues: false } value && value.Positions == index &&
        !Steps[step].Inputs.IsDefaultOrEmpty && Steps[step].Inputs[0] == Steps[step - 1].Inputs[0];

    public bool IsPairedAttention(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is Attention { ReturnWeights: true } weights &&
        Steps[step - 1].Operation is Attention { ReturnWeights: false } context &&
        context == weights.Context() &&
        Steps[step - 1].Inputs.AsSpan().SequenceEqual(Steps[step].Inputs.AsSpan());

    public bool SharesNormalization(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step - 1].Inputs.AsSpan().SequenceEqual(Steps[step].Inputs.AsSpan()) &&
        ((Steps[step - 1].Operation, Steps[step].Operation) switch
        {
            (Normalization previous, Normalization current) =>
                previous.Projection < current.Projection && previous.Project(0) == current.Project(0),
            (LayerNormAdjoint previous, LayerNormAdjoint current) =>
                previous.Projection < current.Projection && previous.Kind == current.Kind && previous.TrailingRank == current.TrailingRank,
            (ChannelNormalization previous, ChannelNormalization current) =>
                previous.Projection < current.Projection && previous.Project(0) == current.Project(0),
            (BatchStage previous, BatchStage current) => current.Follows(previous),
            (BatchStatistics previous, BatchStatistics current) => current.Follows(previous),
            (GroupNormAdjoint previous, GroupNormAdjoint current) =>
                previous.Projection < current.Projection && previous.Groups == current.Groups,
            (WeightScaling previous, WeightScaling current) =>
                previous.Projection < current.Projection && previous.Kind == current.Kind && previous.Axis == current.Axis,
            _ => false
        });

    internal int? FirstGroupProjection(int step)
    {
        if (!SharesNormalization(step)) return null;
        do --step; while (SharesNormalization(step));
        return Steps[step].Operation is BatchStatistics batch ? batch.Projection :
            ((ChannelNormalization)Steps[step].Operation).Projection;
    }

    public bool SharesPackedAttention(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is PackedAttentionProjection current &&
        Steps[step - 1].Operation is PackedAttentionProjection previous &&
        previous.Projection < current.Projection && previous.Heads == current.Heads &&
        Steps[step - 1].Inputs.AsSpan().SequenceEqual(Steps[step].Inputs.AsSpan());

    public bool SharesOptimizer(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is OptimizerProjection current && Steps[step - 1].Operation is OptimizerProjection previous &&
        current.Follows(previous) && Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    public bool SharesCellStep(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is RecurrentCellStep current && Steps[step - 1].Operation is RecurrentCellStep previous &&
        current.Variant == previous.Variant && previous.Projection < current.Projection &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    public bool SharesAttentionResult(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is AttentionResult current && Steps[step - 1].Operation is AttentionResult previous &&
        current.Layer == previous.Layer && current.Backward == previous.Backward && current.Layout == previous.Layout &&
        previous.Projection < current.Projection &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    public bool SharesSelfAttention(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is ProjectedSelfAttention { ReturnWeights: true } weights &&
        Steps[step - 1].Operation is ProjectedSelfAttention { ReturnWeights: false } previous &&
        previous.Weights() == weights && Steps[step - 1].Inputs.AsSpan().SequenceEqual(Steps[step].Inputs.AsSpan());

    internal bool SharesQuantizedCell(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is MatrixRoutine { Function: MatrixFunction.LstmCell, Projection: 1 } &&
        Steps[step - 1].Operation is MatrixRoutine { Function: MatrixFunction.LstmCell, Projection: 0 } &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    internal bool SharesSparseTile(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is MatrixRoutine { Tiled: true } current &&
        Steps[step - 1].Operation is MatrixRoutine previous && previous.Function == current.Function &&
        previous.Projection + 1 == current.Projection &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    internal bool SharesGrid(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is Histogram { EdgeAxis: >= 0 } current &&
        Steps[step - 1].Operation is Histogram previous && previous.EdgeAxis + 1 == current.EdgeAxis &&
        previous.Method == current.Method && previous.CoordinateRows == current.CoordinateRows &&
        previous.Density == current.Density && previous.Weighted == current.Weighted &&
        previous.Bins.AsSpan().SequenceEqual(current.Bins.AsSpan()) &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    internal bool SharesClipping(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is QuantizationSearch current &&
        Steps[step - 1].Operation is QuantizationSearch previous && previous.PairsWith(current) &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    public bool SharesQuantization(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is DynamicQuantization current &&
        Steps[step - 1].Operation is DynamicQuantization previous && previous.Output < current.Output &&
        Steps[step].Inputs.AsSpan().SequenceEqual(Steps[step - 1].Inputs.AsSpan());

    internal bool IsPairedResult(int step) => IsPairedIndex(step) || IsPairedMean(step) || IsPairedExtremum(step)
        || IsPairedAttention(step) || SharesAttentionResult(step) || SharesNormalization(step) || SharesRecurrent(step)
        || SharesCellStep(step) || SharesOptimizer(step) || SharesRecurrentAdjoint(step)
        || SharesPackedAttention(step) || SharesSelfAttention(step) || SharesIndexedPool(step) || SharesPrefix(step)
        || SharesGrid(step) || SharesSparseTile(step) || SharesQuantizedCell(step)
        || SharesOrder(step) || SharesQuantization(step) || SharesClipping(step) || SharesBag(step) || SharesSelection(step)
        || step > 0 && step < Steps.Length && Steps[step - 1].Operation is
            SparseMatrix { ProducesRecords: true } or RaggedBatch { Packed: true };

    internal ValueRole OperandRole(int id) => id >= InputCount
        ? ValueRole.Intermediate : InputRoles.IsEmpty ? ValueRole.Input : InputRoles[id];

    public TensorRegion(IReadOnlyList<TensorSpec> inputs, IReadOnlyList<RegionStep> steps,
        IReadOnlyList<int> outputs, long maxTensorBytes, CancellationToken cancellation = default,
        IReadOnlyList<ValueRole>? inputRoles = null)
    {
        if (!ValidSize(inputs.Count, steps.Count, outputs.Count) || maxTensorBytes < 1)
            throw new InvalidDataException("Invalid region size.");
        TensorBudget = maxTensorBytes;
        InputCount = inputs.Count;
        if (inputRoles != null && (inputRoles.Count != inputs.Count ||
            inputRoles.Any(role => !Enum.IsDefined(role) || role == ValueRole.Output)))
            throw new InvalidDataException("Invalid input tensor roles.");
        InputRoles = inputRoles == null ? [] : [.. inputRoles];
        Steps = [.. steps];
        Outputs = [.. outputs];
        var values = ImmutableArray.CreateBuilder<TensorSpec>(inputs.Count + steps.Count);
        long remaining = maxTensorBytes;
        HashSet<int>? lowPrecisionPorts = null;
        foreach (var input in inputs)
        {
            if (input.IsLowPrecisionFloat) (lowPrecisionPorts ??= []).Add(values.Count);
            if (input.Type == ScalarType.Int16)
                throw new InvalidDataException("CUTLASS metadata is output-only.");
            if (input.VariableAxis.HasValue)
                throw new InvalidDataException("A variable output must be materialized before it can feed a new region.");
            Append(input);
        }
        int ports = 0;
        int nestedSteps = 0;
        int productSteps = 0;
        HashSet<int>? degrees = null;
        HashSet<int>? checkedFloats = null;
        HashSet<int>? quantizationScales = null;
        HashSet<int>? shiftCounts = null;
        HashSet<SequenceBounds>? sequenceBounds = null;
        HashSet<int>? halfWeights = null;
        HashSet<ByteColumns>? byteColumns = null;
        int pendingMatrices = 0;
        foreach (var step in Steps)
        {
            cancellation.ThrowIfCancellationRequested();
            if (step.SourceIndex < -1 || step.Inputs.IsDefaultOrEmpty || (ports = checked(ports + step.Inputs.Length)) > 65536 ||
                !step.Operation.Accepts(step.Inputs.Length))
                throw new InvalidDataException("Invalid region operands.");
            RequiresManaged |= ManagedCpu.RequiresManaged(step.Operation);
            HasRandomDraws |= step.Operation is RandomSample;
            var args = new TensorSpec[step.Inputs.Length];
            for (int i = 0; i < args.Length; i++)
            {
                int index = step.Inputs[i];
                if ((uint)index >= (uint)values.Count) throw new InvalidDataException("Unbound input.");
                if (values[index].IsLowPrecisionFloat) lowPrecisionPorts?.Remove(index);
                if (index >= InputCount && Steps[index - InputCount].Operation is RaggedBatch { Packed: true } &&
                    (step.Operation is not RaggedBatch inputBatch || !inputBatch.NeedsBuffer(i) ||
                        index != values.Count - 1 - (inputBatch.PackedInput - i)))
                    throw new InvalidDataException("A packed sequence was used as a dense input.");
                if (index >= InputCount && Steps[index - InputCount].Operation is SparseMatrix { ProducesRecords: true } &&
                    (step.Operation is not SparseMatrix consumer || !consumer.RequiresRecords(i)))
                    throw new InvalidDataException("Sparse records may only feed a checked sparse operand.");
                if (index >= InputCount && Steps[index - InputCount].Operation is DataSelection)
                    throw new InvalidDataException("A selection with a variable extent must terminate the region.");
                args[i] = values[index];
            }
            if (step.Operation is RaggedBatch batchStep)
            {
                int position = values.Count - InputCount;
                if (batchStep.AssemblesJagged && (position < 1 ||
                    step.Inputs[1] >= InputCount || Steps[position - 1].Inputs[0] != step.Inputs[1]))
                    throw new InvalidDataException("A jagged batch must use its validated offsets.");
                bool upstream = position + 2 < Steps.Length &&
                    Steps[position + 1].Operation is RaggedBatch { IsSource: true } &&
                    Steps[position + 2].Operation is RaggedBatch sumBatch && sumBatch.AcceptsGradient(batchStep);
                if (batchStep.Packed && (position + 1 >= Steps.Length || Outputs.Contains(values.Count) ||
                    !upstream && (Steps[position + 1].Operation is not RaggedBatch nextBatch || !nextBatch.Consumes(batchStep))))
                    throw new InvalidDataException("Nested storage requires an adjacent projection.");
                if (batchStep.Action == RaggedAction.SumGradient && (position < 2 ||
                    step.Inputs[0] != values.Count - 2 || Steps[position - 2].Operation is not RaggedBatch gradientBatch ||
                    !batchStep.AcceptsGradient(gradientBatch)))
                    throw new InvalidDataException("The nested sum has no checked gradient batch.");
                if (!batchStep.IsSource && (position == 0 || step.Inputs[batchStep.PackedInput] != values.Count - 1 ||
                    Steps[position - 1].Operation is not RaggedBatch priorBatch || !batchStep.Consumes(priorBatch)))
                    throw new InvalidDataException("Nested operations require a checked local producer.");
            }
            if (step.Operation is SparseMatrix sparseStage)
            {
                int current = values.Count - InputCount;
                if (!sparseStage.IsSource)
                {
                    if (pendingMatrices != sparseStage.RecordInputs)
                        throw new InvalidDataException("Missing or unused sparse operand.");
                    for (int j = 0; j < pendingMatrices; ++j)
                    {
                        int parent = current - pendingMatrices + j;
                        if (step.Inputs[sparseStage.MatrixSlot + j] != InputCount + parent ||
                            Steps[parent].Operation is not SparseMatrix source || !sparseStage.Consumes(source, j))
                            throw new InvalidDataException("Incompatible sparse producer.");
                        if (sparseStage.IsExtremeAdjoint &&
                            (args.Length != 4 || values[Steps[parent].Inputs[0]].Type != args[3].Type))
                            throw new InvalidDataException("A sparse adjoint requires matching CSR and selection index types.");
                        if (sparseStage.IsField)
                        {
                            int slot = Steps[parent].Inputs[sparseStage.FieldPort];
                            if (slot >= InputCount || sparseStage.IsIndexField && values[slot].Type != ScalarType.Int64)
                                throw new InvalidDataException("A sparse projection needs its original typed source.");
                        }
                    }
                    pendingMatrices = 0;
                }
                if (sparseStage.ProducesRecords)
                {
                    if (++pendingMatrices > 3 || current + 1 >= Steps.Length ||
                        Steps[current + 1].Operation is not SparseMatrix || Outputs.Contains(values.Count))
                        throw new InvalidDataException("An internal sparse matrix must have a dense result.");
                }
            }
            var result = RegionShapes.Infer(step.Operation, args);
            if ((result.IsLowPrecisionFloat || result.Type == ScalarType.Int16) &&
                step.Operation is not (MatrixRoutine { Function: MatrixFunction.GroupedFloat8 } or MatrixRoutine { Tiled: true } or
                    MatrixRoutine { MixedPrecision: true }))
                throw new InvalidDataException("Invalid low precision producer.");
            if (step.Operation is MatrixRoutine { MixedPrecision: true } or MatrixRoutine { Function: MatrixFunction.WeightInt4Split } &&
                step.Inputs[1] >= InputCount)
                throw new InvalidDataException("A packed matrix must be bound with its exact physical weight layout.");
            if (step.Operation is DataSelection terminal)
            {
                if (!Outputs.Contains(values.Count) || step.IsIntermediate)
                    throw new InvalidDataException("Data-dependent selections must be requested outputs.");
                if (terminal.Parameters.HasFlag(DetectionInputs.Limit) && step.Inputs[2] >= InputCount)
                    throw new InvalidDataException("The detection limit must be a bound input.");
                if (!SharesSelection(values.Count - InputCount))
                    remaining -= new SelectionLayout(terminal, args).Workspace;
                if (terminal.View == SelectionView.InverseGrid)
                    remaining -= result.Bytes + sizeof(long) * result.Dimensions.Length;
                HasVariableOutputs |= result.VariableAxis.HasValue;
            }
            // Wider packed tiles depend on the PyTorch build and ISA. They must be
            // folded into the logical product by the FX importer before execution.
            if (step.Operation is MatrixRoutine { Function: MatrixFunction.PackInt4 } && result.Dimensions[0] != 16)
                throw new NotSupportedException("The selected CPU int4 tile is not portable.");
            if (step.Operation is MatrixResultCopy && result.Type is ScalarType.Int8 or ScalarType.UInt8 or ScalarType.Float64)
            {
                int copyIndex = values.Count - InputCount;
                // A fused dropout exposes the very same byte mask that was just consumed.
                bool maskCopy = copyIndex > 0 && result.Type == ScalarType.UInt8 &&
                    Steps[copyIndex - 1].Operation is TensorSeries { Kind: OperationKind.MaskScale, Variant: true } &&
                    Steps[copyIndex - 1].Inputs[1] == step.Inputs[0];
                if (!maskCopy && (step.Inputs[0] < InputCount ||
                    Steps[step.Inputs[0] - InputCount].Operation is not QuantizedTensorOperation))
                    throw new InvalidDataException("A typed copy requires a checked producer or mask.");
            }
            if (step.Operation is ControlFlow control)
            {
                nestedSteps = checked(nestedSteps + control.Steps);
                if (nestedSteps > MaximumSteps - Steps.Length) throw new InvalidDataException("Control step budget exceeded.");
                if (control.Workspace > remaining) throw new InvalidDataException("Control tensor budget exceeded.");
                remaining -= control.Workspace;
            }
            if (step.Operation is BitTransform { Kind: OperationKind.BitShift } shift)
            {
                (shiftCounts ??= []).Add(ShiftInput(step.Inputs[1]));
                if (shift.Arithmetic)
                {
                    remaining -= (long)args[0].Bytes + args[1].Bytes + result.Bytes;
                    if (shift.ShiftRight)
                        remaining -= 2L * args[0].Bytes + args[0].Bytes / sizeof(long) +
                            2L * result.Bytes + sizeof(long);
                }
            }
            if (step.Operation is QuantizedProduct quantized)
            {
                remaining -= new QuantizedLayout(quantized, args).Workspace;
                if (quantized.Rescale)
                {
                    if (step.Inputs[1] >= InputCount || step.Inputs[4] >= InputCount || step.Inputs[6] >= InputCount ||
                        quantized.Window?.HasBias == true && step.Inputs[8] >= InputCount)
                        throw new NotSupportedException("Product scales and bias must be region inputs.");
                    _hasIndexedSteps = true;
                }
            }
            if (step.Operation is DynamicQuantization && !SharesQuantization(values.Count - InputCount))
            {
                if (step.Inputs[0] >= InputCount)
                    throw new NotSupportedException("The dynamic range must be checked before placement.");
                _hasIndexedSteps = true;
                // Unrequested projections still exist as internal outputs of the native operation.
                int current = values.Count - InputCount;
                long reserved = args[0].Bytes / sizeof(float) + sizeof(float) + sizeof(byte);
                do
                {
                    var projection = (DynamicQuantization)Steps[current].Operation;
                    reserved -= projection.Output switch
                    {
                        QuantizedPort.Values => args[0].Bytes / sizeof(float),
                        QuantizedPort.Scale => sizeof(float),
                        _ => sizeof(byte)
                    };
                } while (SharesQuantization(++current));
                remaining -= reserved;
            }
            if (step.Operation is LinearQuantization)
            {
                int scale = step.Inputs[1];
                if (scale < InputCount) (quantizationScales ??= []).Add(scale);
                else if (Steps[scale - InputCount].Operation is not DynamicQuantization { Output: QuantizedPort.Scale })
                    throw new NotSupportedException("Quantization scales must be validated or produced by dynamic quantization.");
            }
            if (step.Operation is FakeQuantization)
                remaining -= 6L * result.Bytes + result.Bytes / sizeof(float) + 4 * sizeof(float);
            if (step.Operation is QuantizationGradient) remaining -= result.Bytes;
            if (step.Operation is AxisOperation { IsSoftmaxGradient: true } gradient)
            {
                var shape = args[0].Dimensions;
                long width = shape[(int)(gradient.Axis < 0 ? gradient.Axis + shape.Length : gradient.Axis)];
                // Two full tensors, the reduced sum with keepdims and one Int64 axis.
                remaining -= 2L * result.Bytes + result.Bytes / width + sizeof(long);
            }
            if (step.Operation is MaskedNormalization masked)
                remaining -= masked.Workspace(result.Bytes, result.Dimensions.AsSpan());
            if (step.Operation.Kind == OperationKind.Det)
                remaining -= (long)args[0].Bytes + 2 * args[0].Dimensions[^1] * sizeof(long);
            if (step.Operation is MatrixRoutine { Function: MatrixFunction.DynamicInt8 } &&
                step.Inputs.Skip(1).All(slot => slot < InputCount))
                (byteColumns ??= []).Add(new(step.Inputs[1],step.Inputs[2],step.Inputs[3],step.Inputs[4],step.Inputs[5]));
            if (step.Operation is MatrixRoutine routine && !SharesSparseTile(values.Count - InputCount) &&
                !SharesQuantizedCell(values.Count - InputCount))
                remaining -= new MatrixLayout(routine, args).Workspace;
            if (step.Operation is SparseMatrix { Action: SparseAction.SolveSystem } system)
                remaining -= SparseMatrixKernel.SolveLayout(system, args[1]).Workspace;
            if (step.Operation is WindowedFourier windows)
                remaining -= new WindowedLayout(windows, args).Workspace;
            if (step.Operation is FourierTransform fourier)
                remaining -= new FourierLayout(fourier, args[0]).Workspace;
            if (step.Operation is SpectralTransform spectrum)
                remaining -= new SpectralLayout(spectrum, args).Workspace;
            if (step.Operation is DeformableConvolution deformation)
                remaining -= new DeformableLayout(deformation, args).Workspace;
            if (step.Operation is TopDetection)
            {
                if (step.Inputs[1] >= InputCount)
                    throw new NotSupportedException("A fixed-size detection needs the current region's score input.");
                _hasIndexedSteps = true;
                remaining -= (7 * result.Dimensions[0] + 6) * sizeof(long);
            }
            if (step.Operation is CacheUpdate cacheUpdate)
            {
                var cacheLayout = new CacheLayout(cacheUpdate, args);
                remaining -= cacheLayout.Workspace;
                if (cacheUpdate.Positioned)
                {
                    if (step.Inputs[2] >= InputCount)
                        throw new NotSupportedException("Cache write positions require validated region inputs.");
                    (sequenceBounds ??= []).Add(new(step.Inputs[2], cacheLayout.LastStart, args[0].Dimensions[0], 0, Wide: true));
                }
            }
            if (step.Operation is MatrixPower power)
                remaining -= power.Exponent == 0
                    ? 2L * result.Bytes + (args[0].Dimensions.Length + 2) * sizeof(long)
                    : (long)Math.Max(0, power.Multiplications - 1) * result.Bytes;
            if (step.Operation is CategoryIndicator indicator)
            {
                if (indicator.Policy == LabelPolicy.Strict)
                {
                    if (step.Inputs[0] >= InputCount)
                        throw new NotSupportedException("Category labels must be checked before placement.");
                    _hasIndexedSteps = true;
                }
                if (indicator.Policy == LabelPolicy.IgnoreNegative)
                    remaining -= args[0].Bytes + args[0].Bytes / sizeof(long);
                remaining -= 3 * sizeof(long);
            }
            if (step.Operation is FiniteDifference derivative)
                remaining -= derivative.Workspace(result.Bytes, result.Dimensions.Length, derivative.Length(result.Dimensions.AsSpan()));
            if (step.Operation is SampledAxis sampled) remaining -= sampled.Workspace;
            if (step.Operation is AxisRange) remaining -= 3 * sizeof(long);
            if (step.Operation is TensorLiteral) remaining -= result.Bytes;
            if (step.Operation is ArithmeticRange series)
                remaining -= 3 * (series.Type == ScalarType.Float32 ? sizeof(float) : sizeof(long));
            if (step.Operation is DenseFill fill) remaining -= (fill.Dimensions.Length + 1) * sizeof(long);
            if (step.Operation is IdentityMatrix { Size: not null })
                remaining -= (long)result.Bytes + 2 * sizeof(long);
            if (step.Operation is ClassIndexLoss classification)
            {
                if (step.Inputs[classification.Labels] >= InputCount)
                    throw new NotSupportedException("Class labels must be checked before placement.");
                _hasIndexedSteps = true;
                var scores = args[classification.Scores];
                remaining -= classification.Workspace(scores.Bytes, args[classification.Labels].Bytes,
                    scores.Dimensions.Length);
            }
            if (step.Operation is MeanVarianceNormalization meanVariance)
                remaining -= 6L * result.Bytes + sizeof(float) + 2 * meanVariance.Axes.Length * sizeof(long);
            if (step.Operation is LpNormalization)
                remaining -= 4L * result.Bytes + 2 * sizeof(float) + sizeof(long);
            if (step.Operation is LocalResponseNormalization) remaining -= 2L * result.Bytes;
            if (step.Operation is GlobalLpPooling global)
            {
                remaining -= (args[0].Dimensions.Length - 2) * sizeof(long);
                if (global.Order > 2) remaining -= 2L * args[0].Bytes + result.Bytes + 2 * sizeof(float);
            }
            if (step.Operation is AffineGrid transform) remaining -= transform.Workspace(result.Bytes);
            if (step.Operation is GridAdjoint spatialGradient)
            {
                remaining -= new GridAdjointLayout(spatialGradient, args).Workspace;
                if (spatialGradient.Sampler != null)
                {
                    if (step.Inputs[2] >= InputCount)
                        throw new NotSupportedException("Sampling coordinates must be validated before placement.");
                    _hasIndexedSteps = true;
                }
            }
            if (step.Operation is GridSampling gridSample) remaining -= gridSample.Workspace(args[1].Bytes);
            if (step.Operation is RoiPooling roi)
            {
                if (step.Inputs[1] >= InputCount || roi.Interpolated && step.Inputs[2] >= InputCount)
                    throw new NotSupportedException("ROI coordinates and indices require validated region inputs.");
                _hasIndexedSteps = true;
                remaining -= new RoiLayout(roi, args[0], args[1], roi.Interpolated ? args[2] : null).Workspace;
            }
            if (step.Operation is ImageColumns patches) remaining -= new ColumnLayout(patches, args[0]).Workspace;
            if (step.Operation is PaddingGradient reversePadding)
                remaining -= new PaddingGradientLayout(reversePadding, args[0], args[1]).Workspace;
            if (step.Operation is SlidingWindow sliding) remaining -= new WindowLayout(sliding, args[0]).Workspace;
            if (step.Operation is MatrixDiagonal diagonal) remaining -= new DiagonalLayout(diagonal, args).Workspace;
            if (step.Operation is GatedLinearUnit gate) remaining -= gate.Workspace(args[gate.SampleIndex].Bytes);
            if (step.Operation is CumulativeExtremum prefixScan && !SharesPrefix(values.Count - InputCount))
                remaining -= new PrefixLayout(prefixScan, args[0], SharesPrefix(values.Count - InputCount + 1)).Workspace;
            if (step.Operation is EmbeddingBagAdjoint reverseBag)
            {
                for (int p = reverseBag.IndexPort; p < step.Inputs.Length; ++p)
                    if (step.Inputs[p] >= InputCount)
                        throw new NotSupportedException("The embedding bag gradient needs validated group data.");
                _hasIndexedSteps = true;
                remaining -= new EmbeddingBagGradientLayout(reverseBag, args).Workspace;
            }
            if (step.Operation is EmbeddingBag bag && !SharesBag(values.Count - InputCount))
            {
                if (step.Inputs[1] >= InputCount || step.Inputs[2] >= InputCount)
                    throw new NotSupportedException("An embedding bag needs validated indices and offsets.");
                _hasIndexedSteps = true;
                remaining -= new EmbeddingBagLayout(bag, args[0], args[1], args[2]).Workspace;
            }
            if (step.Operation is TensorRepeats)
            {
                if (step.Inputs[^1] >= InputCount)
                    throw new NotSupportedException("Tensor repetition needs directly validated counts.");
                _hasIndexedSteps = true;
            }
            if (step.Operation is OrderStatistic selectionOrder && !SharesOrder(values.Count - InputCount))
            {
                if (selectionOrder.K != null || selectionOrder.Mode)
                {
                    if (step.Inputs[0] >= InputCount)
                        throw new NotSupportedException("Mode and k-th selections need directly validated input slices.");
                    _hasIndexedSteps = true;
                }
                remaining -= new OrderStatisticLayout(selectionOrder, args[0]).Workspace;
            }
            if (step.Operation is TensorQuantile quantile)
            {
                if (step.Inputs[1] >= InputCount)
                    throw new NotSupportedException("Quantiles require a validated probability input.");
                _hasIndexedSteps = true;
                remaining -= new QuantileLayout(quantile, args[0], args[1]).Workspace;
            }
            if (step.Operation is MaxUnpooling unpool)
            {
                var unpoolLayout = new UnpoolLayout(unpool, args[0], args[1]);
                remaining -= unpoolLayout.Workspace;
                int positions = step.Inputs[1];
                if (positions < InputCount)
                {
                    remaining -= unpoolLayout.OccupancyBytes;
                    _hasIndexedSteps = true;
                }
                else
                {
                    var generator = Steps[positions - InputCount];
                    if (generator.Operation is not IndexedPooling known ||
                        !unpoolLayout.AcceptsGenerated(known, values[generator.Inputs[0]]))
                        throw new NotSupportedException("Unpooling requires validated or disjoint pooling coordinates.");
                }
            }
            if (step.Operation is IndexedPoolAdjoint poolGradient)
            {
                var gradientLayout = new IndexedPoolGradientLayout(poolGradient, args[0], args[1],
                    step.Inputs.Length == 3 ? args[2] : null);
                int source = step.Inputs.Length == 3 ? step.Inputs[2] - InputCount : -1;
                if (source < 0 && step.Inputs.Length == 3) _hasIndexedSteps = true;
                if (source >= 0)
                {
                    int sourceRank = Steps[source].Operation switch
                    {
                        IndexedPooling { Indices: true } coordinates => coordinates.SpatialRank,
                        FractionalPooling { Indices: true } fractionsSource => fractionsSource.SpatialRank,
                        _ => 0
                    };
                    if (sourceRank != poolGradient.Positions.SpatialRank || Steps[source].Inputs[0] != step.Inputs[1])
                        throw new NotSupportedException("Pooling positions require a checked input or the source plane.");
                }
                remaining -= gradientLayout.Workspace;
            }
            if (step.Operation is FractionalPooling fractions)
            {
                if (step.Inputs[1] >= InputCount)
                    throw new NotSupportedException("Fractional offsets require a validated external input.");
                _hasIndexedSteps = true;
                if (!SharesIndexedPool(values.Count - InputCount))
                    remaining -= new FractionalPoolLayout(fractions, args[0], args[1], SharesIndexedPool(values.Count - InputCount + 1)).Workspace;
            }
            if (step.Operation is IndexedPooling picked && !SharesIndexedPool(values.Count - InputCount))
                remaining -= new IndexedPoolLayout(picked, args[0], SharesIndexedPool(values.Count - InputCount + 1)).Workspace;
            if (step.Operation is ActivatedProduct) remaining -= result.Bytes;
            if (step.Operation is ColumnNorm or NuclearNorm or SliceRenorm)
                remaining -= new MatrixNormLayout(step.Operation, args[0]).Workspace;
            if (step.Operation is PowerBasis)
                remaining -= (args[0].Dimensions.Length + 1L) * sizeof(long) + sizeof(float) + result.Bytes;
            if (step.Operation is DenseContraction dense)
                remaining -= new ContractionLayout(dense, args).Workspace;
            if (step.Operation is SampleLoss sampleLoss)
                remaining -= new SampleLossLayout(sampleLoss, args).Workspace;
            if (step.Operation is RegressionLoss loss) remaining -= loss.Workspace(args[^1].Bytes);
            if (step.Operation.Kind == OperationKind.AddRelu ||
                step.Operation is StatisticalReduction { ReturnMean: true } or ExtremumValue { BothValues: true })
            {
                // Clamp kernels can disagree on signed-zero ties, and the mean
                // computed by Welford differs from sum/count for infinities.
                // aminmax has no observable index to disambiguate signed-zero
                // ties. Check the source before dispatch, including private copies.
                foreach (int operand in step.Inputs)
                {
                    int slot = operand;
                    while (slot >= InputCount && Steps[slot - InputCount].Operation.Kind == OperationKind.Identity)
                        slot = Steps[slot - InputCount].Inputs[0];
                    if (slot >= InputCount)
                        throw new NotSupportedException($"{step.Operation.Kind} requires checked input values.");
                    (checkedFloats ??= []).Add(slot);
                }
            }
            if (step.Operation.Kind == OperationKind.MatMul &&
                (args[0].Dimensions.Length == 1 || args[1].Dimensions.Length == 1))
            {
                // Materialize the row/column and pre-squeeze product, plus one
                // Int64 axis for each promoted operand and each removed axis.
                remaining -= result.Bytes;
                foreach (var argument in args)
                    if (argument.Dimensions.Length == 1) remaining -= (long)argument.Bytes + 2 * sizeof(long);
            }
            if (step.Operation is AffineProduct product)
                remaining -= product.Workspace(args[0].Bytes, args[1].Bytes, product.HasAddend ? args[2].Bytes : 0,
                    result.Bytes, args[0].Dimensions[0]);
            if (step.Operation is OrthogonalPolynomial polynomial)
            {
                if (polynomial.Degree == null)
                {
                    // Private out destinations may introduce a clone of the degree input.
                    // A computed degree cannot be certified before a provider runs.
                    int slot = step.Inputs[1];
                    while (slot >= InputCount && Steps[slot - InputCount].Operation.Kind == OperationKind.Identity)
                        slot = Steps[slot - InputCount].Inputs[0];
                    if (slot >= InputCount) throw new NotSupportedException("A polynomial needs a checked external degree tensor.");
                    (degrees ??= []).Add(slot);
                }
                if (polynomial.Degree == 0) remaining -= result.Dimensions.Length * sizeof(long);
            }
            if (step.Operation is SequencePadding sequences)
                remaining -= new SequencePaddingLayout(sequences, args).Workspace;
            if (step.Operation is SliceUpdate update)
                remaining -= new SliceUpdateLayout(update, args).Workspace;
            if (step.Operation is TransformerEncoder encoder)
                remaining -= new EncoderLayout(encoder, args).Workspace;
            if (step.Operation is ProjectedSelfAttention self)
            {
                if (step.Inputs[0] != step.Inputs[1] || step.Inputs[0] != step.Inputs[2])
                    throw new NotSupportedException("Packed self-attention requires a single shared input.");
                remaining -= new SelfAttentionLayout(self, args, SharesSelfAttention(values.Count - InputCount)).Workspace;
            }
            if (step.Operation is PackedAttentionProjection qkv)
                remaining -= new AttentionProjectionLayout(qkv, args[0], args[1], SharesPackedAttention(values.Count - InputCount)).Workspace;
            if (step.Operation is LayerNormAdjoint normGradient)
                remaining -= new LayerGradientLayout(normGradient, args, SharesNormalization(values.Count - InputCount)).Workspace;
            if (step.Operation is SortedInsertion) remaining -= new InsertionLayout(args[0], args[1]).Workspace;
            if (step.Operation is CovarianceMatrix covariance)
                remaining -= covariance.Cost(args[0].Dimensions.AsSpan()).Workspace;
            if (step.Operation is BatchStage batchStage && !SharesNormalization(values.Count - InputCount))
                remaining -= new BatchStageLayout(batchStage, args).Workspace;
            if (step.Operation is SampleTransform { Law: SampleLaw.Multinomial } or SampleTransform { Law: SampleLaw.Dirichlet })
                remaining -= args[0].Dimensions[^1] * (step.Operation is SampleTransform { Law: SampleLaw.Dirichlet }
                    ? sizeof(double) : sizeof(float));
            if (step.Operation is SobolSequence { Step: SobolStep.Points } sobol)
                remaining -= sobol.Dimension * sizeof(long);
            if (step.Operation is CtcAlignment alignment)
                remaining -= new CtcLayout(alignment, args).Workspace;
            if (step.Operation is MarginObjective) remaining -= MarginLayout.Workspace;
            if (step.Operation is EmbeddingRenorm)
                remaining -= new EmbeddingRenormLayout(args[0], args[1]).Workspace;
            if (step.Operation is TemporalConvolution or ProductGradient or ConvolutionGradient)
                remaining -= new AdjointProductLayout(step.Operation, args).Workspace;
            if (step.Operation is Histogram { Method: not HistogramMethod.Counts })
                remaining -= 8 * (2 * sizeof(float) + sizeof(int));
            if (step.Operation is SetMembership membership)
            {
                int width = args[0].Type == ScalarType.Int64 ? sizeof(long) : sizeof(float);
                remaining -= membership.Cost(result.Bytes, args[1].Bytes / width, width, result.Dimensions.Length).Workspace;
            }
            if (step.Operation is GatherAdjoint lookup)
            {
                if (step.Inputs[lookup.Indices] >= InputCount)
                    throw new NotSupportedException("A lookup derivative requires external indices.");
                _hasIndexedSteps = true;
                remaining -= new GatherGradientLayout(lookup, args).Workspace;
            }
            if (step.Operation is IndexedOperation indexed)
            {
                _hasIndexedSteps = true;
                if (indexed.CoordinateColumns is > 0 and var columns)
                {
                    for (int c = 1; c <= columns; ++c)
                        if (step.Inputs[c] >= InputCount)
                            throw new NotSupportedException("Advanced indexing requires externally checked coordinates.");
                    // The Unsqueeze outputs coexist with the final packed tuple.
                    remaining -= sizeof(long) + (columns == 1 ? 1L : 2L * columns) * args[1].Bytes;
                }
                if (indexed.AxisVector || indexed.ScalarUpdate)
                {
                    var window = RegionShapes.ScatterWindow(indexed, args[0], args[1]);
                    int shapeBytes = window.Dimensions.Length * sizeof(long);
                    remaining -= shapeBytes;
                    if (indexed.AxisVector) remaining -= shapeBytes + (long)args[1].Bytes + 2L * window.Bytes;
                    if (indexed.ScalarUpdate) remaining -= window.Bytes;
                }
                if (indexed.Kind != OperationKind.GatherND && indexed.Reduction == ScatterReduction.None)
                    remaining -= OccupancyBytes(args[0]);
            }
            // Budget unfused intermediates and scalar constants for decompositions.
            remaining -= PointwiseCost.Of(step.Operation).WorkspaceBytes(result.Bytes);
            if (step.Operation is TensorConversion && result.Type == ScalarType.Bool &&
                args[0].Type is ScalarType.Float32 or ScalarType.Int64)
                remaining -= result.Bytes + (args[0].Type == ScalarType.Float32 ? sizeof(float) : sizeof(long));
            if (step.Operation is Clip { Bounds: not null }) remaining -= 2 * sizeof(float);
            if (step.Operation is Triangle) remaining -= sizeof(long);
            if (step.Operation is EinsteinSum contraction)
            {
                var layout = contraction.Equation.Resolve(Array.ConvertAll(args, a => a.Dimensions.ToArray()));
                remaining -= EinsteinSum.WorkspaceBytes(args.Sum(a => (long)a.Bytes), layout.LargestIntermediate);
                if (contraction.Equation.ProductAxes() is { } axisProduct)
                    remaining -= (2 * axisProduct.Output.Length - axisProduct.Left.Length - axisProduct.Right.Length) * sizeof(long);
            }
            if (step.Operation is CumulativeSum scan)
                remaining -= sizeof(long) + (scan.Wide ? 4L * result.Bytes : 0);
            if (step.Operation is CumulativeProduct prefix)
            {
                productSteps += prefix.Length(args[0].Dimensions.AsSpan()) + 4;
                if (productSteps > 4 * MaximumSteps)
                    throw new InvalidDataException("Cumulative products exceed the expansion budget.");
                remaining -= prefix.Workspace(args[0].Dimensions.AsSpan(), result.Bytes);
            }
            if (step.Operation is TensorTiling tile)
                remaining -= tile.Workspace(args[0].Dimensions.Length, args[0].Bytes, result.Bytes);
            if (step.Operation is RankedSelection selection && !IsPairedIndex(values.Count - InputCount))
                remaining -= selection.Workspace(args[0].Bytes, result.Bytes, IsPairedIndex(values.Count - InputCount + 1));
            if (step.Operation is ExtremumValue extremum)
                remaining -= extremum.Workspace(args[0].Bytes, result.Bytes, args[0].Dimensions.Length,
                    IsPairedExtremum(values.Count - InputCount + 1));
            if (step.Operation is IndexReduction indexReduction && !IsPairedExtremum(values.Count - InputCount))
                remaining -= indexReduction.Workspace(args[0].Bytes, result.Bytes, args[0].Dimensions.Length);
            if (step.Operation is StatisticalReduction statistics)
                remaining -= IsPairedMean(values.Count - InputCount)
                    ? statistics.KeepDimensions ? 0L : 2L * result.Bytes
                    : statistics.Workspace(args[0].Bytes / (args[0].Type == ScalarType.Bool ? 1 : sizeof(float)),
                        result.Bytes / (statistics.Logical ? 1 : sizeof(float)));
            if (step.Operation is MeshCoordinate or SequenceAssembly or ChunkConcatenation or FlatSection or CombinationRows)
                remaining -= new AssemblyLayout(step.Operation, args).Workspace;
            if (step.Operation.Kind == OperationKind.Stack) remaining -= (long)result.Bytes + sizeof(long);
            if (step.Operation is TensorRoll roll) remaining -= new RollLayout(roll, args[0]).Workspace;
            if (step.Operation is QuarterTurn turn) remaining -= turn.Workspace(result.Bytes);
            if (step.Operation is SliceOperation slice)
                remaining -= 4L * slice.Axes.Length * sizeof(long) + (slice.RemoveAxis ? result.Bytes : 0);
            if (step.Operation.Kind == OperationKind.ExpandLike)
                remaining -= result.Dimensions.Length * sizeof(long);
            if (step.Operation is ChannelRearrangement rearrangement)
            {
                int rank = rearrangement.Kind == OperationKind.ChannelShuffle ? 4 : 6;
                remaining -= 2L * result.Bytes + (rank + result.Dimensions.Length) * sizeof(long);
            }
            if (step.Operation is TensorPadding padding)
            {
                remaining -= padding.Pads.Length * sizeof(long) + (padding.Mode == BorderMode.Constant ? sizeof(float) : 0);
                // DirectML receives a nonnegative pad following an explicit crop.
                if (padding.Crops && padding.Extends)
                    IndexExpansionBytes = checked(IndexExpansionBytes + padding.Pads.Length * sizeof(long) +
                        Math.Min(args[0].Bytes, result.Bytes));
            }
            if (step.Operation is AveragePoolAdjoint averageGradient)
                remaining -= new AverageGradientLayout(averageGradient, args[0], args[1]).Workspace;
            if (step.Operation is ResizeAdjoint adjoint) remaining -= adjoint.Cost(args[0].Bytes).Workspace;
            if (step.Operation is FilteredResize filtered) remaining -= filtered.Cost(args[0].Bytes, false).Workspace;
            else if (step.Operation is ResizeOperation resize) remaining -= resize.ParameterBytes;
            // These decompositions use a boolean workspace and also return a boolean tensor.
            if (step.Operation.Kind == OperationKind.NotEqual) remaining -= result.Bytes;
            if (step.Operation.Kind == OperationKind.IsFinite) remaining -= 3L * result.Bytes;
            if (step.Operation is BatchStatistics batch)
                remaining -= new BatchStatisticsLayout(batch, args, FirstGroupProjection(values.Count - InputCount)).Workspace;
            if (step.Operation is ChannelNormalization { Groups: not null } group)
                remaining -= new GroupLayout(group, args, FirstGroupProjection(values.Count - InputCount)).Workspace;
            if (step.Operation is GroupNormAdjoint groupGradient)
                remaining -= new GroupLayout(groupGradient, args, SharesNormalization(values.Count - InputCount)).Workspace;
            if (step.Operation is VectorMetric metric)
                remaining -= new MetricLayout(metric, args).Workspace;
            if (step.Operation is WeightScaling weights)
                remaining -= new WeightScalingLayout(weights, args,
                    SharesNormalization(values.Count - InputCount + (weights.Projection == 0 ? 1 : 0))).Workspace;
            if (step.Operation.Kind == OperationKind.Where && result.Type == ScalarType.Bool)
            {
                // Reserve the negated condition and both masked branches used by boolean lowering.
                remaining -= args[0].Bytes + 2L * result.Bytes;
            }
            if (step.Operation is RotaryEmbedding rotation)
            {
                if (rotation.Indexed)
                {
                    if (step.Inputs[3] >= InputCount)
                        throw new NotSupportedException("Rotary positions must be checked before execution.");
                    _hasIndexedSteps = true;
                }
                // Cache gathers, slices, products, reassembly and shape constants.
                remaining -= (rotation.Interleaved ? 9L : 7L) * result.Bytes + 32 * sizeof(long);
            }
            if (step.Operation is Normalization { HasScale: false } unit && !SharesNormalization(values.Count - InputCount))
            {
                var scaleShape = RegionShapes.UnitScale(unit, args[0]);
                remaining -= (long)scaleShape.Bytes + scaleShape.Dimensions.Length * sizeof(long) + sizeof(float);
            }
            if (step.Operation is Normalization { Kind: OperationKind.RMSNormalization, Projection: 1 } rms)
            {
                // Squared input, mean, regularized mean, denominator and the constant axes and epsilon.
                int rank = args[0].Dimensions.Length;
                long width = rms.Axis < 0 ? -rms.Axis : rank - rms.Axis;
                long x = SharesNormalization(values.Count - InputCount) ? 2L * args[0].Bytes : args[0].Bytes;
                remaining -= x + 3 * result.Bytes + width * sizeof(long) + sizeof(float);
            }
            else if (step.Operation is Normalization { Projection: > 0 } norm)
            {
                int current = values.Count - InputCount;
                bool shared = SharesNormalization(current);
                // ONNX always computes Y. Keep its temporary only when the caller
                // did not request it. Some providers also need Mean before InvStdDev.
                if (!shared) remaining -= args[0].Bytes;
                if (norm.Projection == 2 && (!shared || Steps[current - 1].Operation is not Normalization { Projection: 1 }))
                    remaining -= result.Bytes;
            }
            if (step.Operation is SequenceReversal reverse)
            {
                int slot = step.Inputs[1];
                if (slot >= InputCount)
                    throw new NotSupportedException("Sequence lengths must be validated before placement.");
                remaining -= args[1].Bytes + args[1].Dimensions[0] + 2 * sizeof(long);
                var shape = args[0].Dimensions;
                // The indexed lowering uses Int32 rows, one predicate and two reshape descriptors.
                long rows = shape[0] * shape[1];
                IndexExpansionBytes = checked(IndexExpansionBytes + args[0].Bytes +
                    (6 * sizeof(int) + sizeof(byte)) * rows + (shape[0] + shape[1]) * 3 * sizeof(int) +
                    (shape.Length + 4) * sizeof(long));
                (sequenceBounds ??= []).Add(new(slot, shape[reverse.TimeAxis], shape[reverse.BatchAxis], 0, Wide: true));
            }
            if (step.Operation is RecurrentLayer recurrent && !SharesRecurrent(values.Count - InputCount))
            {
                var layout = new RecurrentExecution(recurrent, args);
                remaining -= layout.Workspace;
                if (recurrent.HalfWeights)
                {
                    int start = 1 + (recurrent.Ports.Lengths ? 1 : 0) + recurrent.States;
                    for (int p = start; p < step.Inputs.Length; p += recurrent.Matrices)
                    {
                        int w = step.Inputs[p], r = step.Inputs[p+1];
                        if (w >= InputCount || r >= InputCount)
                            throw new NotSupportedException("Packed matrices need validation before placement.");
                        (halfWeights ??= []).Add(w);
                        halfWeights.Add(r);
                    }
                }
                RecurrentScratch = checked(RecurrentScratch + layout.ExpandedWorkspace);
                if (recurrent.LengthInput is >= 0 and var port)
                {
                    int slot = step.Inputs[port];
                    if (slot >= InputCount)
                        throw new NotSupportedException("Sequence lengths must be validated before placement.");
                    long rows = recurrent.Layout == RecurrentLayout.Packed ? args[0].Dimensions[0] : 0;
                    (sequenceBounds ??= []).Add(new(slot, layout.Geometry.Frames, layout.Geometry.Batch, rows));
                }
            }
            if (step.Operation is RandomSample sample)
                remaining -= sample.Distribution switch
                {
                    SampleDistribution.Categorical => 2L * args[0].Bytes + result.Bytes,
                    SampleDistribution.Bernoulli => 2L * args[0].Bytes + result.Bytes,
                    _ => sample.Dimensions.Length * sizeof(long)
                };
            if (step.Operation is ConvolutionCombination combinedWindow)
                remaining -= new CombinedConvolutionLayout(combinedWindow, args).Workspace;
            if (step.Operation is GradientScale scaleStage)
                remaining -= new GradientScaleLayout(scaleStage, args).Workspace;
            if (step.Operation is OptimizerProjection optimizerProjection && !SharesOptimizer(values.Count - InputCount))
                remaining -= new OptimizerLayout(optimizerProjection, args).Workspace;
            if (step.Operation is RecurrentAdjoint sequenceAdjoint && !SharesRecurrentAdjoint(values.Count - InputCount))
                remaining -= new RecurrentAdjointLayout(sequenceAdjoint,args).Workspace;
            if (step.Operation is RecurrentCellStep cellStep && !SharesCellStep(values.Count - InputCount))
                remaining -= new RecurrentCellLayout(cellStep, args).Workspace;
            if (step.Operation is AttentionResult attentionResult && !SharesAttentionResult(values.Count - InputCount))
                remaining -= new AttentionResultLayout(attentionResult, args).Workspace;
            if (step.Operation is Attention attention)
                remaining -= AttentionLayout.Resolve(attention, args).Workspace(attention,
                    IsPairedAttention(values.Count - InputCount));
            Append(result);
        }
        if (lowPrecisionPorts is { Count: > 0 } ||
            Outputs.Any(id => (uint)id >= (uint)values.Count ||
            id < InputCount && values[id].IsLowPrecisionFloat ||
            values[id].Type == ScalarType.Int64 && (id < InputCount ||
                Steps[id - InputCount].Operation is not (TensorExtent or IndexReduction or RankedSelection or IndexedPooling or
                    GatherOperation { Kind: OperationKind.Gather } or TensorOperation { Kind: OperationKind.Where } or
                    FractionalPooling { Indices: true } or
                    QuantizedTensorOperation { Function: AffineFunction.ChannelZeroPoints } or SparseIndexTransform or
                    RaggedBatch { IntegerMetadata: true } or PackedSequence { Metadata: true } or
                    SparseMatrix { IsIndexField: true } or
                    SpecialArithmetic { Kind: OperationKind.Gcd or OperationKind.Lcm } or
                    Histogram { Method: HistogramMethod.Counts } or
                    TensorSeries { Kind: OperationKind.CountNonZero or OperationKind.NonZeroStatic } or
                    TensorRepeats { Indices: true } or SobolSequence or
                    MatrixRoutine { Function: MatrixFunction.Rank or MatrixFunction.LeastSquares } or MatrixResultCopy or
                    EmbeddingBag { Projection: > 0 } or
                    CumulativeExtremum or SortedInsertion or OrderStatistic { Indices: true } or TensorConversion or
                    TensorBitCast or BitTransform or TensorTiling or Triangle or CumulativeScan or SequencePadding or SequenceReversal or
                    RandomSample or SampleTransform or TopDetection or DataSelection or TensorLiteral or ArithmeticRange or DenseFill or AxisRange or IdentityMatrix or CategoryIndicator or
                    TensorOperation { Kind: OperationKind.Identity or OperationKind.Add or OperationKind.Sub or
                        OperationKind.Mul }))) ||
            Outputs.Distinct().Count() != Outputs.Length)
            throw new InvalidDataException("Invalid region outputs.");
        Values = values.MoveToImmutable();
        _degreeInputs = degrees == null ? [] : [.. degrees];
        _checkedFloats = checkedFloats == null ? [] : [.. checkedFloats];
        _quantizationScales = quantizationScales == null ? [] : [.. quantizationScales];
        _shiftInputs = shiftCounts == null ? [] : [.. shiftCounts];
        _sequenceBounds = sequenceBounds == null ? [] : [.. sequenceBounds];
        _halfWeights = halfWeights == null ? [] : [.. halfWeights];
        _byteColumns = byteColumns == null ? [] : [.. byteColumns];
        TensorBytes = maxTensorBytes - remaining;

        void Append(TensorSpec spec)
        {
            if (spec.Bytes > remaining) throw new InvalidDataException("Tensor budget exceeded.");
            remaining -= spec.Bytes;
            values.Add(spec);
        }
    }
}
