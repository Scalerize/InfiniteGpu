using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace InfiniteGPU.Compute.Models;

public sealed partial class PhasedWeights
{
    /// <summary>A single logical matrix backed by a bounded succession of row ranges.
    /// No consumer holds a handle to an interval while loading its successor.</summary>
    private sealed class IntervalRows(ProjectionRows source, WeightPhasePlan.RowPlan plan, bool sharedEmbedding)
        : IIndexedMatrixRows, IBFloat16Rows, IMatrixVector
    {
        public int Rows => plan.Rows;
        public int Columns => source.Columns;
        private bool Blocked => plan.Tensor.Packing != null ||
            plan.Tensor is { Encoding: null, StorageType: "U8" or "F8_E4M3" };
        private bool SupportsGgml => plan.Tensor is { StorageType: "U8", Encoding: { } format } &&
            GgmlVector.Supports(format);
        public bool SupportsBFloat16 => SupportsGgml || plan.Tensor.StorageType == "BF16" ||
            Blocked && BlockMatrixReader.CanReduce(plan.Tensor.Packing, Columns);
        public int MaxBatch => Blocked ? BlockMatrixReader.BatchSize(plan.Tensor.Packing, Rows, Columns) : 1;
        public float? ActivationScale { get; } = Calibration(source, plan.Tensor);
        public ActivationQuantization? Activation { get; } = plan.Tensor.Packing is { Scaled: true } format
            ? BlockMatrixReader.Calibration(format, format.Scales?.Input?.ScaleType == null
                ? null : source.Owner._fixed.Resolve(format.InputScaleName(plan.Tensor.Name))) : null;

        private static float? Calibration(ProjectionRows projection, TensorShape tensor)
        {
            if (tensor is not { Packing: null, Encoding: null, StorageType: "U8" } ||
                !tensor.Name.EndsWith(".weight", StringComparison.Ordinal)) return null;
            string name = BlockMatrix.InputScaleName(tensor.Name);
            var fixedWeights = projection.Owner._fixed;
            return fixedWeights.Contains(name) ? BlockMatrixReader.Scalar(fixedWeights.Resolve(name)) : null;
        }

        public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation) =>
            Read(first, count, target, cancellation);

        public void ReadBFloat16Rows(int first, int count, Span<ushort> target, CancellationToken cancellation) =>
            Read(first, count, target, cancellation);

        private void Read<T>(int first, int count, Span<T> target, CancellationToken ct) where T : unmanaged
        {
            if (first < 0 || count <= 0 || first > Rows - count || target.Length != (long)count * Columns)
                throw new ArgumentOutOfRangeException(nameof(first));
            while (count > 0)
            {
                int phase = plan.First + first / plan.Height;
                using var part = source.Owner.Acquire(source, ct, plan, phase);
                int local = first % plan.Height;
                int take = Math.Min(count, part.Rows.Rows - local);
                int size = take * Columns;
                if (typeof(T) == typeof(float))
                    part.Rows.ReadRows(local, take, MemoryMarshal.Cast<T, float>(target[..size]), ct);
                else if (part.Rows is IBFloat16Rows { SupportsBFloat16: true } bf)
                    bf.ReadBFloat16Rows(local, take, MemoryMarshal.Cast<T, ushort>(target[..size]), ct);
                else throw new InvalidDataException("A projection interval does not support BF16.");
                first += take;
                count -= take;
                target = target[size..];
            }
        }

        public bool TryMultiply(ReadOnlySpan<float> input, Span<float> output, CancellationToken cancellation)
        {
            if (!SupportsGgml && !(Blocked && SupportsBFloat16 && Fma.IsSupported)) return false;
            int batch = input.Length / Columns;
            if (batch < 1 || batch > MaxBatch || input.Length != (long)batch * Columns ||
                output.Length != (long)batch * Rows || input.Overlaps(output))
                throw new ArgumentException("Incompatible quantized vector projection.");
            for (int i = plan.First; i < plan.End; i++)
            {
                using var part = source.Owner.Acquire(source, cancellation, plan, i);
                int offset = plan.StartRow(i), rows = part.Rows.Rows;
                var first = output.Slice(offset, rows);
                bool applied = batch == 1
                    ? part.Rows is IMatrixVector vector && vector.TryMultiply(input, first, cancellation)
                    : part.Rows is BlockMatrixReader packed &&
                        packed.TryMultiplyBatch(input, output.Slice(offset, (batch - 1) * Rows + rows), cancellation, Rows);
                if (!applied) throw new InvalidDataException("A quantized row interval changed encoding.");
            }
            return true;
        }

        public void Gather(ReadOnlySpan<int> indices, Span<float> target, CancellationToken cancellation)
        {
            if (target.Length != (long)indices.Length * Columns || indices.ContainsAnyExceptInRange(0, Rows - 1))
                throw new ArgumentException("Invalid projection row indices.");
            // Contiguous positions need neither per-row file reads nor sorted ordinals.
            // Still acquire every phase in the same order as for arbitrary token IDs.
            if (indices.Length > 0 && Consecutive(indices))
            {
                ReadConsecutive(indices[0], indices.Length, target, cancellation);
                return;
            }
            // Sort local positions once, retaining the requested output order and duplicates.
            // A tied output visits intervals in ascending order. Start a lookup
            // at the opposite end to reuse its last file. The order depends only
            // on the assignment, never on the requested tokens or prior session.
            Span<long> order = indices.Length <= 128 ? stackalloc long[indices.Length] : new long[indices.Length];
            for (int i = 0; i < indices.Length; ++i) order[i] = ((long)indices[i] << 32) | (uint)i;
            order.Sort();
            if (sharedEmbedding) order.Reverse();
            int cursor = 0;
            for (int partIndex = 0; partIndex < plan.Count; ++partIndex)
            {
                int i = sharedEmbedding ? plan.End - 1 - partIndex : plan.First + partIndex;
                using var part = source.Owner.Acquire(source, cancellation, plan, i);
                int start = plan.StartRow(i), end = start + part.Rows.Rows;
                while (cursor < order.Length)
                {
                    int row = (int)(order[cursor] >> 32);
                    if (row < start || row >= end) break;
                    int position = unchecked((int)order[cursor++]);
                    var data = target.Slice(position * Columns, Columns);
                    part.Rows.ReadRows(row - start, 1, data, cancellation);
                    while (cursor < order.Length && order[cursor] >> 32 == row)
                    {
                        int duplicate = unchecked((int)order[cursor++]);
                        data.CopyTo(target.Slice(duplicate * Columns, Columns));
                    }
                }
            }
        }

        private static bool Consecutive(ReadOnlySpan<int> indices)
        {
            for (int i = 1; i < indices.Length; i++)
                if (indices[i] != indices[0] + i) return false;
            return true;
        }

        private void ReadConsecutive(int first, int count, Span<float> target, CancellationToken ct)
        {
            for (int n = 0; n < plan.Count; n++)
            {
                int i = sharedEmbedding ? plan.End - 1 - n : plan.First + n;
                using var part = source.Owner.Acquire(source, ct, plan, i);
                int start = plan.StartRow(i);
                int from = Math.Max(first, start);
                int take = Math.Min(first + count, start + part.Rows.Rows) - from;
                if (take > 0)
                    part.Rows.ReadRows(from - start, take, target.Slice((from - first) * Columns, take * Columns), ct);
            }
        }

        public void Dispose() { }
    }
}
