using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

public sealed partial class TensorRegion
{
    private readonly int[] _shiftInputs;

    private int ShiftInput(int slot)
    {
        // A private out destination can be a checked dense copy of the actual count tensor.
        while (slot >= InputCount)
        {
            var producer = Steps[slot - InputCount];
            if (producer.Operation is not TensorOperation { Kind: OperationKind.Identity })
                throw new NotSupportedException("Shift counts must be region inputs or exact copies.");
            slot = producer.Inputs[0];
        }
        return slot;
    }

    // Reject undefined shift counts at the boundary, before a native kernel can evaluate them.
    private void ValidateShift(int slot, IRegionInputs inputs, CancellationToken cancellation)
    {
        if (slot >= inputs.Count || inputs[slot].Length != Values[slot].Bytes)
            throw new InvalidDataException("Incorrect shift count buffer length.");
        ReadOnlySpan<byte> bytes = inputs[slot];
        bool wide = Values[slot].Type == ScalarType.Int64;
        var words = wide ? MemoryMarshal.Cast<byte, long>(bytes) : default;
        int length = wide ? words.Length : bytes.Length;
        const int block = 4096;
        for (int offset = 0; offset < length;)
        {
            cancellation.ThrowIfCancellationRequested();
            int size = Math.Min(block, length - offset);
            if (wide ? words.Slice(offset, size).ContainsAnyExceptInRange(0L, 63L)
                     : bytes.Slice(offset, size).ContainsAnyExceptInRange((byte)0, (byte)7))
                throw new InvalidDataException("Shift count exceeds the integer width.");
            offset += size;
        }
    }
}
