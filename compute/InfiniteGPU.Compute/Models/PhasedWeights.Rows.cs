namespace InfiniteGPU.Compute.Models;

public sealed partial class PhasedWeights
{
    // The operator graph retains this descriptor, never a handle to an obsolete
    // phase. Its dimensions are available before the first byte is requested.
    private sealed class ProjectionRows : IMatrixRows
    {
        private readonly TensorShape _tensor;
        private readonly GgmlProjectionWorkspace? _workspace;
        internal PhasedWeights Owner { get; }
        internal string Name => _tensor.Name;
        internal int Index { get; }
        internal int Expert { get; }
        public bool Transposed => _tensor.Packing is { Channels: true };
        public int Rows { get; }
        public int Columns { get; }

        internal ProjectionRows(PhasedWeights owner, TensorShape tensor, int index, GgmlProjectionWorkspace? workspace,
            int expert = -1)
        {
            int count = tensor.Dimensions.Length == 3 ? checked((int)tensor.Dimensions[0]) : 1;
            if (expert < -1 || expert >= count) throw new ArgumentOutOfRangeException(nameof(expert));
            Expert = expert;
            Owner = owner;
            _tensor = tensor;
            _workspace = workspace;
            Index = index;
            (long rows, long columns) = tensor.Packing?.LogicalDimensions(tensor) ??
                (tensor.Dimensions[^2], tensor.Dimensions[^1]);
            if (Transposed) (rows, columns) = (columns, rows);
            if (tensor.Encoding is { } encoding && tensor.StorageType == "U8")
            {
                var block = GgmlBlock.For(encoding);
                if (columns % block.Bytes != 0) throw new InvalidDataException("Misaligned GGML projection.");
                columns = checked(columns / block.Bytes * block.Elements);
            }
            else if (tensor.Packing == null && tensor.StorageType == "U8") columns = checked(columns * 2);
            Rows = checked((int)rows);
            Columns = checked((int)columns);
        }

        internal IMatrixRows Create(SafeTensorArchive source)
        {
            if (_tensor.Packing is { } packing)
            {
                if (packing.Channels) return new ChannelMatrixRows(_tensor, source);
                var dimensions = source.Resolve(Name).Dimensions;
                var shape = dimensions[0] == _tensor.Dimensions[0] ? _tensor : _tensor with { Dimensions = dimensions };
                var interval = packing.Scaled && dimensions.Length == 2 ? Owner._plan.RowsFor(Name) : null;
                var matrix = packing.Scaled
                    ? BlockMatrix.Grouped(shape, key => source.Contains(key) ? source.Resolve(key) : Owner._fixed.Resolve(key),
                        interval?.StartRow(Owner._index) ?? 0, interval?.SourceRows ?? 0)
                    : BlockMatrix.Grouped(shape, source);
                if (Expert >= 0 && _tensor.Dimensions.Length == 3)
                    matrix = matrix.Select(Expert, checked((int)dimensions[0]));
                return new BlockMatrixReader(matrix);
            }
            var tensor = source.Resolve(Name);
            if (Expert >= 0 && tensor.Dimensions.Length == 3)
                tensor = ExpertMatrixFile.Select(tensor, Expert, tensor.Length / tensor.Dimensions[0]);
            if (_tensor.Encoding is { } encoding && tensor.DType == "U8")
                return new GgufMatrixRows(tensor, encoding, _workspace);
            if (BlockMatrix.IsCompressed(tensor))
                return new BlockMatrixReader(BlockMatrix.Bind(tensor, key => source.Contains(key) ? source.Resolve(key) :
                    Owner._fixed.Contains(key) ? Owner._fixed.Resolve(key) : null));
            return new DenseMatrixRows(tensor);
        }

        public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
        {
            using var lease = Open(this, cancellation);
            lease.Rows.ReadRows(first, count, target, cancellation);
        }

        public void Dispose() { } // Ownership of all real readers belongs to the stage's phased source.
    }
}
