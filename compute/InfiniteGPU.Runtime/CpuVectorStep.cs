using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>One dense instruction for both region byte buffers and typed ONNX outputs.
/// A feed, initializer or requested result must never become scratch storage.</summary>
internal readonly struct CpuVectorStep
{
    private readonly int _left;
    private readonly int _right;
    private readonly int _slot;
    private readonly int _bytes;
    private readonly int _reuse = -1;
    private readonly OperationKind _kind;
    private readonly ScalarType _type;
    private readonly CpuBroadcast? _broadcast;

    internal CpuVectorStep(RegionStep step, TensorRegion region, int index, int[] last)
    {
        _kind = step.Operation.Kind;
        _left = step.Inputs[0];
        _right = step.Inputs.Length == 2 ? step.Inputs[1] : -1;
        _slot = region.InputCount + index;
        _bytes = region.Values[_slot].Bytes;
        _type = region.Values[_slot].Type;
        if (_right >= 0 && _type == ScalarType.Float32)
            _broadcast = CpuBroadcast.Create(region.Values[_left], region.Values[_right], region.Values[_slot]);
        foreach (int id in step.Inputs)
        {
            if (id < region.InputCount || last[id] != index || region.Values[id].Bytes != _bytes ||
                !CpuVectors.Supports(region, id - region.InputCount)) continue;
            _reuse = id;
            break;
        }
    }

    internal void Execute<T>(T[][] slots, IRegionInputs? feeds, CancellationToken token) where T : unmanaged
    {
        var left = Read(_left, slots, feeds);
        var right = _right < 0 ? default : Read(_right, slots, feeds);
        var output = _reuse < 0 ? GC.AllocateUninitializedArray<T>(_bytes / Unsafe.SizeOf<T>()) : slots[_reuse];
        var bytes = MemoryMarshal.AsBytes(output.AsSpan());
        if (_type == ScalarType.Int32) CpuIntegerVectors.Run<int>(_kind, left, right, bytes, token);
        else if (_type == ScalarType.Int64) CpuIntegerVectors.Run<long>(_kind, left, right, bytes, token);
        else if (_type == ScalarType.UInt64) CpuIntegerVectors.Run<ulong>(_kind, left, right, bytes, token);
        else if (_broadcast == null) CpuVectors.Run(_kind, left, right, bytes, token);
        else _broadcast.Run(_kind, left, right, bytes, token);
        slots[_slot] = output;
        if (_reuse >= 0) slots[_reuse] = null!;
    }

    private static ReadOnlySpan<byte> Read<T>(int id, T[][] slots, IRegionInputs? feeds) where T : unmanaged =>
        feeds != null && id < feeds.Count ? feeds[id] : MemoryMarshal.AsBytes(slots[id].AsSpan());
}
