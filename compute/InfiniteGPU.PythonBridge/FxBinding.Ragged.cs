using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Compute.Operators.RaggedAction;

namespace InfiniteGPU.PythonBridge;

public sealed partial class FxBinding
{
    // Do not accept a provider's dimensions merely because each integer is in
    // range. Compare every value to this call's own lengths, shapes or mask.
    private void ValidateBatchMetadata(RaggedBatch operation, int slot, ReadOnlySpan<long> result)
    {
        while (slot >= Program.InputCount)
        {
            var step = Program.Steps[slot - Program.InputCount];
            if (step.Operation is not RaggedBatch producer) break;
            if (producer.Action is Example or SelectGradient or SumGradient)
            {
                slot = step.Inputs[producer.PackedInput];
                continue;
            }

            var ports = step.Inputs;
            if (producer.AssemblesJagged)
            {
                var offsets = MemoryMarshal.Cast<byte, long>(Input(ports[1]));
                if (offsets[0] != 0 || offsets[^1] != producer.Capacity / producer.Width) throw Invalid();
                for (int i = 0; i < producer.Batch; ++i)
                {
                    if (offsets[i + 1] < offsets[i] || offsets[i + 1] > offsets[^1]) throw Invalid();
                    if (operation.Action == JaggedLengths && result[i] != offsets[i + 1] - offsets[i]) throw Invalid();
                }
                if (operation.Action == JaggedOffsets && !offsets.SequenceEqual(result)) throw Invalid();
                return;
            }

            var sizes = producer.Action is Padded or RaggedAction.Buffer ?
                MemoryMarshal.Cast<byte, long>(Input(ports[1])) : default;
            int width = producer.Width;
            if (width == 0)
            {
                if (sizes.IsEmpty || sizes[1] < 1 || sizes[1] > operation.Capacity) throw Invalid();
                width = (int)sizes[1];
            }
            int position = 0;
            for (int i = 0; i < producer.Batch; ++i)
            {
                long rows;
                if (producer.Action == Masked)
                {
                    int extent = (int)Program.Values[ports[0]].Dimensions[1];
                    var mask = Input(ports[1]).Slice(i * extent, extent);
                    int n = mask.IndexOf((byte)0);
                    rows = n < 0 ? extent : n;
                    if (mask[..(int)rows].ContainsAnyExcept((byte)1) || mask[(int)rows..].ContainsAnyExcept((byte)0))
                        throw Invalid();
                }
                else if (producer.Action == RaggedAction.List) rows = Program.Values[ports[i]].Dimensions[0];
                else if (!sizes.IsEmpty && sizes[2 * i + 1] == width) rows = sizes[2 * i];
                else throw Invalid();
                if (rows < 0 || rows > (operation.Capacity - position) / width ||
                    producer.Action == Padded && rows > Program.Values[ports[0]].Dimensions[1] ||
                    operation.Action == Sizes && (result[2 * i] != rows || result[2 * i + 1] != width) ||
                    operation.Action == Strides && (result[2 * i] != width || result[2 * i + 1] != 1) ||
                    operation.Action == Offsets && result[i] != position) throw Invalid();
                position += (int)rows * width;
            }
            return;
        }
        throw Invalid();

        ReadOnlySpan<byte> Input(int index) => (uint)index < Data.Count ? Data[index] :
            throw new NotSupportedException("Nested metadata requires verifiable input buffers.");
        static InvalidDataException Invalid() => new("A nested descriptor differs from the original batch.");
    }
}
