using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed partial class TensorRegion
{
    private readonly bool _hasIndexedSteps;
    private readonly int[] _degreeInputs;
    private readonly int[] _checkedFloats;
    private readonly int[] _quantizationScales;
    private readonly record struct ByteColumns(int Weight,int Offsets,int Bias,int Scale,int Zero);
    private readonly ByteColumns[] _byteColumns;
    public bool RequiresInputValidation => _hasIndexedSteps || _degreeInputs.Length != 0 ||
        _checkedFloats.Length != 0 || _quantizationScales.Length != 0 || _shiftInputs.Length != 0 ||
        _sequenceBounds.Length != 0 || _halfWeights.Length != 0 || _byteColumns.Length != 0;

    private static int OccupancyBytes(TensorSpec data) => (data.Bytes / sizeof(float) + 7) / 8;

    /// <summary>Reject invalid tuples and ambiguous writes before native execution or remote staging.</summary>
    public void ValidateIndexedInputs(IReadOnlyList<byte[]> inputs, CancellationToken cancellation)
    {
        if (RequiresInputValidation) ValidateRegionInputs(new ArrayInputs(inputs), cancellation);
    }

    private sealed class ArrayInputs(IReadOnlyList<byte[]> tensors) : IRegionInputs
    {
        public int Count => tensors.Count;
        public ReadOnlySpan<byte> this[int slot] => tensors[slot];
    }

    /// <summary>Validate the current frame. The program stores no reference to the supplied buffers.</summary>
    public void ValidateRegionInputs(IRegionInputs inputs, CancellationToken cancellation)
    {
        foreach (var bounds in _sequenceBounds) bounds.Check(inputs, cancellation);
        // Check an externally supplied packed product once per distinct set
        // of columns. A recurrent projection can reuse it at every time step.
        foreach (var columns in _byteColumns)
        {
            ReadOnlySpan<byte> Buffer(int index) =>
                (uint)index < inputs.Count && inputs[index].Length == Values[index].Bytes
                    ? inputs[index] : throw new InvalidDataException("Incorrect affine weight buffer length.");
            var parameters = new AffineParameters(BitConverter.ToSingle(Buffer(columns.Scale)),
                BitConverter.ToInt32(Buffer(columns.Zero)),true);
            ManagedLinearAlgebra.ValidateByteColumns((int)Values[columns.Weight].Dimensions[1],
                MemoryMarshal.Cast<byte,sbyte>(Buffer(columns.Weight)),
                MemoryMarshal.Cast<byte,float>(Buffer(columns.Bias)),
                MemoryMarshal.Cast<byte,int>(Buffer(columns.Offsets)),parameters.ZeroPoint,cancellation);
        }
        foreach (int matrix in _halfWeights)
        {
            if ((uint)matrix >= inputs.Count || inputs[matrix].Length != Values[matrix].Bytes)
                throw new InvalidDataException("Invalid recurrent weight buffer.");
            CheckHalfWeights(inputs[matrix], cancellation);
        }
        foreach (int slot in _shiftInputs) ValidateShift(slot, inputs, cancellation);
        foreach (int slot in _quantizationScales)
        {
            if (slot >= inputs.Count || inputs[slot].Length != Values[slot].Bytes)
                throw new InvalidDataException("Incorrect quantization scale buffer length.");
            var scales = MemoryMarshal.Cast<byte, float>(inputs[slot]);
            for (int i = 0; i < scales.Length; i++)
            {
                if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                if (scales[i] <= 0 || !float.IsNormal(scales[i]) || !float.IsNormal(1f / scales[i]))
                    throw new InvalidDataException("Invalid quantization scale.");
            }
        }
        foreach (int slot in _checkedFloats)
        {
            if (slot >= inputs.Count || inputs[slot].Length != Values[slot].Bytes)
                throw new InvalidDataException("Incorrect checked FP32 input length.");
            var source = MemoryMarshal.Cast<byte, float>(inputs[slot]);
            for (int i = 0; i < source.Length; i++)
            {
                if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                if (!float.IsFinite(source[i]) || source[i] == 0 && float.IsNegative(source[i]))
                    throw new NotSupportedException("This operation requires finite inputs without negative zeros.");
            }
        }
        foreach (int slot in _degreeInputs)
        {
            if (slot >= inputs.Count || inputs[slot].Length != Values[slot].Bytes)
                throw new InvalidDataException("Incorrect polynomial degree buffer length.");
            var degrees = MemoryMarshal.Cast<byte, float>(inputs[slot]);
            for (int i = 0; i < degrees.Length; i++)
            {
                if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                OrthogonalPolynomial.ValidateDegree(degrees[i]);
            }
        }
        if (!_hasIndexedSteps) return;

        void CheckCoordinates(int slot, long limit)
        {
            if (slot >= inputs.Count || inputs[slot].Length != Values[slot].Bytes)
                throw new InvalidDataException("Incorrect lookup index buffer length.");
            var ids = MemoryMarshal.Cast<byte, long>(inputs[slot]);
            for (int i = 0; i < ids.Length; ++i)
            {
                if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                if ((ulong)ids[i] >= (ulong)limit)
                    throw new InvalidDataException("Lookup gradient index outside its source dimension.");
            }
        }

        Span<long> extent = stackalloc long[32];
        int stepIndex = -1;
        foreach (var step in Steps)
        {
            stepIndex++;
            if (step.Operation is DynamicQuantization dynamicQuantization)
            {
                if (SharesQuantization(stepIndex)) continue;
                int source = step.Inputs[0];
                if (source >= inputs.Count || inputs[source].Length != Values[source].Bytes)
                    throw new InvalidDataException("Missing dynamic quantization input.");
                dynamicQuantization.Validate(MemoryMarshal.Cast<byte, float>(inputs[source]), cancellation);
                continue;
            }
            if (step.Operation is QuantizedProduct { Rescale: true })
            {
                cancellation.ThrowIfCancellationRequested();
                QuantizedLayout.ValidateRescale(this, step, inputs, cancellation);
                continue;
            }
            if (step.Operation is EmbeddingBagAdjoint reverseBag)
            {
                var reverseBagLayout = new EmbeddingBagGradientLayout(reverseBag,
                    step.Inputs.Select(i => Values[i]).ToArray());
                for (int p = reverseBag.IndexPort; p < step.Inputs.Length; ++p)
                    if (step.Inputs[p] >= inputs.Count) throw new InvalidDataException("Missing bag partition input.");
                CheckCoordinates(step.Inputs[reverseBag.IndexPort], reverseBagLayout.Vocabulary);
                // The device reads owner and count tensors directly, never unchecked offsets.
                reverseBagLayout.ValidateGrouping(inputs[step.Inputs[reverseBag.OwnerPort]],
                    reverseBag.HasOffsets ? inputs[step.Inputs[reverseBag.IndexPort + 1]] : [],
                    reverseBag.PerSample ? [] : inputs[step.Inputs[reverseBag.CountPort]],
                    reverseBag.PerSample ? [] : inputs[step.Inputs[reverseBag.CountPort + 1]], cancellation);
                continue;
            }
            if (step.Operation is EmbeddingBag bag)
            {
                if (SharesBag(stepIndex)) continue;
                int table = step.Inputs[0], ids = step.Inputs[1], offsets = step.Inputs[2];
                if (offsets >= inputs.Count) throw new InvalidDataException("Missing embedding bag offsets.");
                var bagLayout = new EmbeddingBagLayout(bag, Values[table], Values[ids], Values[offsets]);
                CheckCoordinates(ids, bagLayout.Vocabulary);
                bagLayout.ValidateOffsets(inputs[offsets], bag.IncludeLastOffset, cancellation);
                continue;
            }
            if (step.Operation is TensorRepeats repeat)
            {
                var plan = new RepeatLayout(repeat, [.. step.Inputs.Select(id => Values[id])]);
                plan.Check(MemoryMarshal.Cast<byte, long>(inputs[step.Inputs[^1]]), cancellation);
                continue;
            }
            if (step.Operation is GridAdjoint { Sampler: not null })
            {
                int gridPort = step.Inputs[2];
                if (gridPort >= inputs.Count || inputs[gridPort].Length != Values[gridPort].Bytes)
                    throw new InvalidDataException("Incorrect grid buffer length.");
                var coordinates = MemoryMarshal.Cast<byte, float>(inputs[gridPort]);
                for (int i = 0; i < coordinates.Length; ++i)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if (!float.IsFinite(coordinates[i]))
                        throw new NotSupportedException("Sampling gradients require finite grid coordinates.");
                }
                continue;
            }
            if (step.Operation is OrderStatistic { Mode: true })
            {
                if (!SharesOrder(stepIndex))
                    OrderStatisticLayout.ValidateMode(inputs[step.Inputs[0]], cancellation);
                continue;
            }
            if (step.Operation is OrderStatistic { K: not null } targetRank)
            {
                if (SharesOrder(stepIndex)) continue;
                int samples = step.Inputs[0];
                if (samples >= inputs.Count) throw new InvalidDataException("Missing ranked sample input.");
                new OrderStatisticLayout(targetRank, Values[samples]).ValidateDistinct(inputs[samples], cancellation);
                continue;
            }
            if (step.Operation is TensorQuantile)
            {
                int probabilityInput = step.Inputs[1];
                if (probabilityInput >= inputs.Count || inputs[probabilityInput].Length != Values[probabilityInput].Bytes)
                    throw new InvalidDataException("Incorrect quantile probability buffer length.");
                var probabilities = MemoryMarshal.Cast<byte, float>(inputs[probabilityInput]);
                for (int i = 0; i < probabilities.Length; ++i)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if (probabilities[i] is not (>= 0 and <= 1))
                        throw new InvalidDataException("A quantile probability must be between zero and one.");
                }
                continue;
            }
            if (step.Operation is TopDetection detection)
            {
                int scores = step.Inputs[1];
                DetectionLayout.Validate(detection, Values[scores], scores, inputs, cancellation);
                continue;
            }
            if (step.Operation is RoiPooling roi)
            {
                int boxes = step.Inputs[1], batches = roi.Interpolated ? step.Inputs[2] : -1;
                new RoiLayout(roi, Values[step.Inputs[0]], Values[boxes], roi.Interpolated ? Values[batches] : null)
                    .Validate(inputs, boxes, batches, cancellation);
                continue;
            }
            if (step.Operation is MaxUnpooling unpool)
            {
                int positionInput = step.Inputs[1];
                if (positionInput < InputCount)
                {
                    if (positionInput >= inputs.Count) throw new InvalidDataException("Missing unpooling coordinates.");
                    new UnpoolLayout(unpool, Values[step.Inputs[0]], Values[positionInput])
                        .Validate(inputs[positionInput], cancellation);
                }
                continue;
            }
            if (step.Operation is FractionalPooling)
            {
                int sampleSlot = step.Inputs[1];
                if (sampleSlot >= inputs.Count || inputs[sampleSlot].Length != Values[sampleSlot].Bytes)
                    throw new InvalidDataException("Incorrect fractional sampling buffer.");
                var phase = MemoryMarshal.Cast<byte, float>(inputs[sampleSlot]);
                for (int i = 0; i < phase.Length; ++i)
                {
                    if ((i & 4095) == 0) cancellation.ThrowIfCancellationRequested();
                    if (!(phase[i] >= 0 && phase[i] < 1))
                        throw new InvalidDataException("Fractional offsets must lie in [0,1).");
                }
                continue;
            }
            if (step.Operation is IndexedPoolAdjoint poolGradient)
            {
                if (step.Inputs.Length == 2) continue;
                int positionInput = step.Inputs[2];
                if (positionInput < InputCount)
                {
                    var poolDimensions = Values[step.Inputs[1]].Dimensions;
                    long volume = 1;
                    for (int d = 1; d <= poolGradient.Positions.SpatialRank; ++d) volume *= poolDimensions[^d];
                    CheckCoordinates(positionInput, volume);
                }
                continue;
            }
            if (step.Operation is GatherAdjoint lookup)
            {
                int lookupSlot = step.Inputs[lookup.Indices];
                var shape = lookup.Kind == OperationKind.GatherElementsGradient
                    ? Values[step.Inputs[1]].Dimensions : lookup.SourceShape;
                long limit = shape[lookup.Dimension(shape.Length)];
                CheckCoordinates(lookupSlot, limit);
                continue;
            }
            if (step.Operation is CategoryIndicator { Policy: LabelPolicy.Strict } indicator)
            {
                int categorySlot = step.Inputs[0];
                if (categorySlot >= inputs.Count || inputs[categorySlot].Length != Values[categorySlot].Bytes)
                    throw new InvalidDataException("Incorrect label buffer length.");
                var categories = MemoryMarshal.Cast<byte, long>(inputs[categorySlot]);
                for (int i = 0; i < categories.Length; ++i)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if ((ulong)categories[i] >= (ulong)indicator.Depth)
                        throw new InvalidDataException("Category index out of range.");
                }
                continue;
            }
            if (step.Operation is ClassIndexLoss classification)
            {
                int labelSlot = step.Inputs[classification.Labels];
                if (labelSlot >= inputs.Count || inputs[labelSlot].Length != Values[labelSlot].Bytes)
                    throw new InvalidDataException("Incorrect class index buffer length.");
                long classes = Values[step.Inputs[classification.Scores]].Dimensions[1];
                var labels = MemoryMarshal.Cast<byte, long>(inputs[labelSlot]);
                for (int i = 0; i < labels.Length; ++i)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if ((ulong)labels[i] >= (ulong)classes && labels[i] != classification.IgnoreIndex)
                        throw new InvalidDataException("Class index out of range.");
                }
                continue;
            }
            if (step.Operation is RotaryEmbedding { Indexed: true })
            {
                int positionSlot = step.Inputs[3];
                if (positionSlot >= inputs.Count || inputs[positionSlot].Length != Values[positionSlot].Bytes)
                    throw new InvalidDataException("Incorrect rotary position buffer length.");
                var positions = MemoryMarshal.Cast<byte, long>(inputs[positionSlot]);
                long limit = Values[step.Inputs[1]].Dimensions[0];
                for (int i = 0; i < positions.Length; i++)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if ((ulong)positions[i] >= (ulong)limit)
                        throw new InvalidDataException("Rotary position outside the cache.");
                }
                continue;
            }
            if (step.Operation is not IndexedOperation op) continue;
            cancellation.ThrowIfCancellationRequested();
            var data = Values[step.Inputs[0]];
            int slot = step.Inputs[1];
            var indices = Values[slot];
            scoped ReadOnlySpan<long> values;
            if (slot < InputCount)
            {
                if (slot >= inputs.Count || inputs[slot].Length != indices.Bytes)
                    throw new InvalidDataException("Incorrect index buffer length.");
                values = MemoryMarshal.Cast<byte, long>(inputs[slot]);
            }
            else
            {
                var computed = Steps[slot - InputCount];
                if (computed.Operation is not TensorExtent measure)
                    throw new InvalidDataException("Expected static index dimensions.");
                var shape = Values[computed.Inputs[0]].Dimensions.AsSpan();
                if (measure.Kind == OperationKind.Size)
                {
                    long count = 1;
                    foreach (var dimension in shape) count = checked(count * dimension);
                    extent[0] = count;
                }
                else
                {
                    var (start, length) = measure.Slice(shape.Length);
                    shape.Slice(start, length).CopyTo(extent);
                }
                values = extent[..(indices.Bytes / sizeof(long))];
            }

            var dims = data.Dimensions.AsSpan();
            var slots = indices.Dimensions.AsSpan();
            byte[]? occupied = op.Kind != OperationKind.GatherND && op.Reduction == ScatterReduction.None
                ? new byte[OccupancyBytes(data)] : null;
            if (op.CoordinateColumns is > 0 and var columns)
            {
                for (int c = 2; c <= columns; ++c)
                {
                    int columnSlot = step.Inputs[c];
                    if (columnSlot >= inputs.Count || inputs[columnSlot].Length != indices.Bytes)
                        throw new InvalidDataException("Incorrect coordinate buffer size.");
                }
                for (int row = 0; row < values.Length; ++row)
                {
                    if ((row & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    int coordinate = Index(values[row], dims[0]);
                    for (int c = 1; c < columns; ++c)
                    {
                        long value = MemoryMarshal.Cast<byte, long>(inputs[step.Inputs[1 + c]])[row];
                        coordinate = checked(coordinate * (int)dims[c] + Index(value, dims[c]));
                    }
                    if (occupied != null) Mark(occupied, coordinate);
                }
                continue;
            }
            if (op.Kind == OperationKind.ScatterElements)
            {
                int axis = (int)(op.Axis < 0 ? op.Axis + dims.Length : op.Axis);
                for (int i = 0; i < values.Length; i++)
                {
                    if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                    if (!op.AllowNegative && values[i] < 0)
                        throw new InvalidDataException("This scatter does not accept negative indices.");
                    int column = Index(values[i], dims[axis]);
                    if (occupied == null) continue;
                    if (op.AxisVector)
                    {
                        // Whole slices overlap exactly when their axis coordinates do.
                        Mark(occupied, column);
                        continue;
                    }
                    int rest = i, stride = 1, key = 0;
                    for (int a = slots.Length - 1; a >= 0; a--)
                    {
                        int coordinate = a == axis ? column : rest % (int)slots[a];
                        key += coordinate * stride;
                        rest /= (int)slots[a];
                        stride *= (int)dims[a];
                    }
                    Mark(occupied, key);
                }
                continue;
            }

            int width = (int)slots[^1];
            for (int i = 0; i < values.Length; i += width)
            {
                if ((i & 1023) == 0) cancellation.ThrowIfCancellationRequested();
                int key = 0;
                for (int j = 0; j < width; j++)
                {
                    int size = (int)dims[op.BatchDimensions + j];
                    key = key * size + Index(values[i + j], size);
                }
                if (occupied != null) Mark(occupied, key);
            }
        }
    }

    private static int Index(long coordinate, long size)
    {
        if (coordinate < -size || coordinate >= size) throw new InvalidDataException("Index is outside the data tensor.");
        return (int)(coordinate < 0 ? coordinate + size : coordinate);
    }

    private static void Mark(byte[] occupied, int index)
    {
        byte flag = (byte)(1 << (index & 7));
        ref byte entry = ref occupied[index >> 3];
        if ((entry & flag) != 0) throw new InvalidDataException("Repeated scatter index without a reduction.");
        entry |= flag;
    }
}
