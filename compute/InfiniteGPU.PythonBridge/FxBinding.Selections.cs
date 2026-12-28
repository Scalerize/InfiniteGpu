using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.PythonBridge;

public sealed partial class FxBinding
{
    private readonly bool _denseSelection;

    internal IReadOnlyList<FxTensor> ForInterpreter(IReadOnlyList<FxTensor> outputs)
    {
        if (_denseSelection) return outputs;
        FxTensor[]? restored = null;
        for (int i = 0; i < outputs.Count; ++i)
        {
            int step = Outputs[i] - Program.InputCount;
            if (step >= 0 && Program.Steps[step].Operation is AttentionResult { Backward: true } or
                AttentionResult { Projection: 1 })
            {
                (restored ??= [.. outputs])[i] = outputs[i] with { SequenceMajor = true };
                continue;
            }
            if (step < 0 || Program.Steps[step].Operation is not DataSelection
                { View: SelectionView.CoordinateRows }) continue;
            (restored ??= [.. outputs])[i] = outputs[i] with { CoordinateRows = true };
        }
        return restored ?? outputs;
    }

    private static void CheckSelectionInputs(DataSelection selection, FxAtenCall call,
        IReadOnlyList<FxTensor> inputs, CancellationToken token)
    {
        if (selection.Kind != OperationKind.Unique) return;
        // Sorting NaNs and merging differently signed zeros varies by provider.
        // Validate the whole floating input before choosing a processor.
        if (call.Slots[0] >= inputs.Count)
            throw new NotSupportedException("A unique selection requires a checked dense input.");
        var input = inputs[call.Slots[0]];
        if (input.Type != FxElementType.Float32) return;
        var values = MemoryMarshal.Cast<byte, float>(input.Data);
        for (int i = 0; i < values.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!float.IsFinite(values[i]) || values[i] == 0 && float.IsNegative(values[i]))
                throw new NotSupportedException("Unique requires finite values without negative zeros.");
        }
    }

    private void ValidateSelections(IReadOnlyList<FxTensor> tensors)
    {
        var lengths = new Dictionary<int, int>();
        Dictionary<int, FxTensor?[]>? columns = null;
        Dictionary<int, FxTensor>? counts = null;
        for (int i = 0; i < tensors.Count; ++i)
        {
            int id = Outputs[i] - Program.InputCount;
            if (id >= 0 && Program.Steps[id].Operation is DataSelection { View: SelectionView.Consecutive, Projection: 3 })
            {
                (counts ??= []).TryAdd(First(id), tensors[i]);
                continue;
            }
            if (id < 0 || Program.Steps[id].Operation is not DataSelection
                { Kind: OperationKind.Unique, Projection: 0 }) continue;
            int size = tensors[i].Shape[Program.Values[Outputs[i]].VariableAxis!.Value];
            if (size <= 0 || !lengths.TryAdd(id, size) && lengths[id] != size) throw InvalidSelection();
        }
        for (int i = 0; i < tensors.Count; i++)
        {
            int id = Outputs[i] - Program.InputCount;
            if (id < 0 || Program.Steps[id].Operation is not DataSelection selection) continue;
            var input = Program.Values[Program.Steps[id].Inputs[0]];
            var source = input.Dimensions.AsSpan();
            var tensor = tensors[i];
            if (selection.View == SelectionView.CoordinateColumn)
            {
                int group = First(id);
                columns ??= [];
                if (!columns.TryGetValue(group, out var fields)) columns[group] = fields = new FxTensor?[source.Length];
                int column = selection.Projection;
                foreach (long position in MemoryMarshal.Cast<byte,long>(tensor.Data))
                    if ((ulong)position >= (ulong)source[column]) throw InvalidSelection();
                if (fields[column] is { } duplicate && !duplicate.Data.AsSpan().SequenceEqual(tensor.Data)) throw InvalidSelection();
                fields[column] = tensor;
                continue;
            }
            if (selection.View == SelectionView.CoordinateRows)
            {
                var coordinates = MemoryMarshal.Cast<byte, long>(tensor.Data);
                long previous = -1;
                for (int start = 0; start < coordinates.Length; start += source.Length)
                {
                    long next = 0;
                    for (int d = 0; d < source.Length; ++d)
                    {
                        long position = coordinates[start + d];
                        if ((ulong)position >= (ulong)source[d]) throw InvalidSelection();
                        next = next * source[d] + position;
                    }
                    if (next <= previous) throw InvalidSelection();
                    previous = next;
                }
            }
            if (selection.Kind != OperationKind.Unique) continue;
            int first = id;
            while (Program.SharesSelection(first)) --first;
            if (Program.Steps[first].Operation is not DataSelection { Projection: 0 }) throw InvalidSelection();
            if (!lengths.TryGetValue(first, out int size)) throw InvalidSelection();
            if (selection.Projection == 2)
            {
                if (selection.View == SelectionView.Consecutive)
                {
                    ReadOnlySpan<long> sizes = counts != null && counts.TryGetValue(first, out var occurrence)
                        ? MemoryMarshal.Cast<byte,long>(occurrence.Data) : default;
                    if (!sizes.IsEmpty && sizes.Length != size) throw InvalidSelection();
                    int previous = -1;
                    long current = 0;
                    foreach (long index in MemoryMarshal.Cast<byte,long>(tensor.Data))
                    {
                        if ((ulong)index >= (ulong)size) throw InvalidSelection();
                        if (index != previous)
                        {
                            if (index != previous + 1 ||
                                previous >= 0 && !sizes.IsEmpty && sizes[previous] != current) throw InvalidSelection();
                            ++previous;
                            current = 0;
                        }
                        ++current;
                    }
                    if (previous != size - 1 || !sizes.IsEmpty && sizes[previous] != current) throw InvalidSelection();
                    continue;
                }
                foreach (long index in MemoryMarshal.Cast<byte, long>(tensor.Data))
                    if ((ulong)index >= (ulong)size) throw InvalidSelection();
            }
            if (selection.Projection == 3)
            {
                if (tensor.Shape[0] != size) throw InvalidSelection();
                long remaining = selection.Axis is int axis
                    ? source[axis < 0 ? axis + source.Length : axis]
                    : input.Bytes / (input.Type == ScalarType.Int64 ? sizeof(long) : sizeof(float));
                foreach (long count in MemoryMarshal.Cast<byte, long>(tensor.Data))
                {
                    if (count < 1 || count > remaining) throw InvalidSelection();
                    remaining -= count;
                }
                if (remaining != 0) throw InvalidSelection();
            }
        }
        if (columns != null)
            foreach (var (group, vectors) in columns)
            {
                int length = vectors.First(v => v != null)!.Shape[0];
                if (vectors.Any(v => v != null && v.Shape[0] != length)) throw InvalidSelection();
                if (vectors.Any(v => v == null)) continue;
                var dims = Program.Values[Program.Steps[group].Inputs[0]].Dimensions;
                long previous = -1;
                for (int i = 0; i < length; ++i)
                {
                    long index = 0;
                    for (int d = 0; d < vectors.Length; ++d)
                        index = index * dims[d] + MemoryMarshal.Cast<byte,long>(vectors[d]!.Data)[i];
                    if (index <= previous) throw InvalidSelection();
                    previous = index;
                }
            }
        int First(int step)
        {
            while (Program.SharesSelection(step)) --step;
            return step;
        }
        static InvalidDataException InvalidSelection() => new("Malformed ATen selection result.");
    }
}
