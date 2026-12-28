using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Size-less constructors can bind only to externally supplied
/// coordinates. Recompute the same dimensions before consuming their values.</summary>
public static class SparseDimensions
{
    public static (int Rows, int Columns) Infer(SparseStorage storage, IReadOnlyList<TensorSpec> inputs,
        ReadOnlyMemory<byte>[] data, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(storage) || data.Length != inputs.Count ||
            inputs.Count != (storage == SparseStorage.Coo ? 2 : 3)) throw Invalid();
        for (int i = 0; i < inputs.Count; ++i)
            if (inputs[i].IsAffineQuantized || data[i].Length != inputs[i].Bytes) throw Invalid();
        var values = inputs[^1];
        if (values.Type != ScalarType.Float32 || values.Dimensions.IsEmpty) throw Invalid();
        if (storage == SparseStorage.Coo)
        {
            if (inputs[0].Type != ScalarType.Int64 || inputs[0].Dimensions is not [2, var entries] ||
                values.Dimensions.Length != 1 || entries != values.Dimensions[0]) throw Invalid();
            var indices = MemoryMarshal.Cast<byte, long>(data[0].Span);
            int rows = 0, columns = 0;
            for (int i = 0; i < (int)entries; ++i)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                rows = Math.Max(rows, Size(indices[i]));
                columns = Math.Max(columns, Size(indices[i + (int)entries]));
            }
            return (rows, columns);
        }

        bool horizontal = storage is SparseStorage.Csr or SparseStorage.Bsr;
        bool blocks = storage is SparseStorage.Bsr or SparseStorage.Bsc;
        if (inputs[0].Type is not (ScalarType.Int32 or ScalarType.Int64) || inputs[1].Type != inputs[0].Type ||
            inputs[0].Dimensions is not [var outer] || outer < 2 || inputs[1].Dimensions is not [var inner] ||
            values.Dimensions.Length != (blocks ? 3 : 1) || values.Dimensions[0] != inner) throw Invalid();
        long height = blocks ? values.Dimensions[1] : 1;
        long width = blocks ? values.Dimensions[2] : 1;
        var index = new SparseIndexKernel.IndexReader(inputs[1], data[1].Span);
        int minor = 0;
        for (int i = 0; i < index.Count; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            minor = Math.Max(minor, Size(index[i]));
        }
        long m = (horizontal ? outer - 1 : minor) * height;
        long n = (horizontal ? minor : outer - 1) * width;
        if (m > int.MaxValue || n > int.MaxValue) throw Invalid();
        return ((int)m, (int)n);
    }

    private static int Size(long coordinate) => coordinate is >= 0 and < int.MaxValue
        ? (int)coordinate + 1 : throw Invalid();

    private static InvalidDataException Invalid() => new("Invalid or unbounded sparse extent.");
}
