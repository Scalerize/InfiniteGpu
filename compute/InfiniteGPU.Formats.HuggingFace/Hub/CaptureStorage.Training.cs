using System.Buffers;
using System.Buffers.Binary;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed partial class CaptureStorage
{
    /// <summary>Convert a bounded, explicitly requested training state. Inference uses only physical views.</summary>
    internal byte[] Materialize(byte[] source, CancellationToken ct)
    {
        if (source.Length != SourceBytes || LogicalBytes > Array.MaxLength) throw Invalid();
        var result = GC.AllocateUninitializedArray<byte>((int)LogicalBytes);
        BinaryPrimitives.WriteInt64LittleEndian(result, Header.Length);
        Header.CopyTo(result, sizeof(long));
        foreach (var (name, logical) in Logical)
        {
            ct.ThrowIfCancellationRequested();
            var view = Resolve(name);
            var weight = view.Tensor;
            int length = checked((int)weight.Length);
            var target = result.AsMemory(checked((int)logical.Offset), length);
            if (view.Permutation == null)
            {
                CopyDense(source, weight, target);
                continue;
            }

            byte[]? scratch = null;
            try
            {
                ReadOnlyMemory<byte> raw;
                if (weight.SourceLayout?.Parts is { Length: > 1 })
                {
                    scratch = ArrayPool<byte>.Shared.Rent(length);
                    CopyDense(source, weight, scratch.AsMemory(0, length));
                    raw = scratch.AsMemory(0, length);
                }
                else raw = source.AsMemory(checked((int)weight.Offset), length);
                int width = checked((int)TensorSource.ByteLength(logical.DType, []));
                int outputs = checked((int)logical.Dimensions[0]), inputs = checked((int)logical.Dimensions[1]);
                TensorTransfer.Permute(raw, target, width, outputs, inputs, length / width / outputs / inputs);
            }
            finally
            {
                if (scratch != null) ArrayPool<byte>.Shared.Return(scratch);
            }
        }
        return result;
    }

    private void CopyDense(byte[] source, WeightSlice tensor, Memory<byte> output)
    {
        if (Storage == null)
        {
            source.AsMemory(checked((int)tensor.Offset), output.Length).CopyTo(output);
            return;
        }
        foreach (var piece in Storage.Split(new(tensor.File, tensor.Offset, output.Length, output.Length, output)))
            piece.CopyFrom(source);
    }
}
