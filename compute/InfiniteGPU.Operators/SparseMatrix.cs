namespace InfiniteGPU.Compute.Operators;

public enum SparseStorage { Coo, Csr, Csc, Bsr, Bsc }

public enum SparseAction
{
    Construct, Dense, Sum, Product, AddProduct, RowMean, RowMaximum, RowMinimum, FromDense,
    NormOne, NormTwo, Diagonals, Coalesce, Reflag, Softmax, LogSoftmax,
    ExpandRows, ExpandColumns, ExpandAll, Mask, SumBackward, HybridProduct, Resize, ResizeClear,
    SampledProduct, SumRows, ProductRows,
    Copy, ResizeLike, ProjectMask, SparseProduct, SparseAddProduct, SoftmaxGradient, LogSoftmaxGradient,
    EmbeddingGrad, BagGrad, GatherRows, GatherColumns, EmptyCoo, SolveSystem,
    StoredCoordinates, StoredOffsets, StoredIndices, StoredValues, MaximumAdjoint, MinimumAdjoint
}

/// <summary>One of the adjacent steps in a sparse matrix region. Only the
/// dense result may escape. The intermediate has one 12-byte record per value.</summary>
public sealed record SparseMatrix : PortableOperation
{
    public const int CellBytes = 12;
    public SparseStorage Storage { get; }
    public SparseAction Action { get; }
    public int Rows { get; }
    public int Columns { get; }
    public bool Coalesced { get; }
    public bool InferSize { get; }
    public float Alpha { get; }
    public float Beta { get; }
    public int BlockRows { get; }
    public int BlockColumns { get; }
    public int SourceColumns { get; }
    public bool IsIndexedGradient => Action is SparseAction.EmbeddingGrad or SparseAction.BagGrad or
        SparseAction.GatherRows or SparseAction.GatherColumns;
    public bool IsField => Action is >= SparseAction.StoredCoordinates and <= SparseAction.StoredValues;
    public bool IsExtremeAdjoint => Action is SparseAction.MaximumAdjoint or SparseAction.MinimumAdjoint;
    public bool IsIndexField => IsField && Action != SparseAction.StoredValues;
    public int FieldPort => Action switch
    {
        SparseAction.StoredOffsets or SparseAction.StoredCoordinates => 0,
        SparseAction.StoredIndices => 1,
        SparseAction.StoredValues => Storage == SparseStorage.Coo ? 1 : 2,
        _ => throw new InvalidOperationException("Not a stored sparse component.")
    };
    public bool IsSource => IsIndexedGradient || Action is SparseAction.Construct or SparseAction.FromDense or
        SparseAction.Diagonals or SparseAction.EmptyCoo;
    public bool IsBroadcast => Action is SparseAction.ExpandRows or SparseAction.ExpandColumns or SparseAction.ExpandAll;
    public bool ProducesRecords => IsSource || IsBroadcast || Action is SparseAction.Coalesce or
        SparseAction.Reflag or SparseAction.Softmax or SparseAction.LogSoftmax or
        SparseAction.Mask or SparseAction.SumBackward or SparseAction.HybridProduct or
        SparseAction.Resize or SparseAction.ResizeClear or SparseAction.SampledProduct or
        SparseAction.SumRows or SparseAction.ProductRows || RecordInputs > 1;
    public int RecordInputs => Action switch
    {
        SparseAction.SoftmaxGradient or SparseAction.LogSoftmaxGradient => 3,
        SparseAction.Copy or SparseAction.ResizeLike or SparseAction.ProjectMask or
            SparseAction.SparseProduct or SparseAction.SparseAddProduct => 2,
        _ => IsSource ? 0 : 1
    };
    public bool RequiresRecords(int input) => input >= MatrixSlot && input < MatrixSlot + RecordInputs;
    public int MatrixSlot => Action is SparseAction.AddProduct or SparseAction.Mask or SparseAction.SumBackward ? 1 : 0;

    public SparseMatrix(SparseStorage storage, SparseAction action, int rows, int columns,
        bool coalesced = false, float alpha = 1, float beta = 1, bool inferSize = false,
        int blockRows = 1, int blockColumns = 1, int sourceColumns = 0) : base(OperationKind.LinearAlgebra)
    {
        if (!Enum.IsDefined(storage) || !Enum.IsDefined(action) || rows < 1 || columns < 1 ||
            coalesced && storage != SparseStorage.Coo || inferSize && action != SparseAction.Construct ||
            blockRows <= 0 || blockColumns <= 0 || rows % blockRows != 0 || columns % blockColumns != 0 ||
            (blockRows != 1 || blockColumns != 1) &&
                (action != SparseAction.FromDense || storage is not (SparseStorage.Bsr or SparseStorage.Bsc)) ||
            storage is SparseStorage.Bsc or SparseStorage.Bsr or SparseStorage.Csc &&
                action is not (SparseAction.Construct or SparseAction.FromDense or SparseAction.Dense or
                    SparseAction.StoredValues or SparseAction.StoredOffsets or SparseAction.StoredIndices) ||
            action is >= SparseAction.StoredCoordinates and <= SparseAction.StoredValues && (storage is SparseStorage.Bsc or SparseStorage.Bsr ||
                action == SparseAction.StoredCoordinates && storage != SparseStorage.Coo ||
                action is SparseAction.StoredOffsets or SparseAction.StoredIndices && storage == SparseStorage.Coo) ||
            action is SparseAction.RowMean or SparseAction.RowMaximum or SparseAction.RowMinimum or SparseAction.SampledProduct or
                SparseAction.SumRows or SparseAction.ProductRows or SparseAction.MaximumAdjoint or
                SparseAction.MinimumAdjoint && storage != SparseStorage.Csr ||
            (action == SparseAction.Sum || action is >= SparseAction.NormOne and <= SparseAction.ResizeClear) &&
                storage != SparseStorage.Coo ||
            (action == SparseAction.SolveSystem ? storage != SparseStorage.Csr || rows != columns :
                action is >= SparseAction.Copy and < SparseAction.StoredCoordinates && (storage != SparseStorage.Coo || coalesced)) ||
            (action is SparseAction.HybridProduct or SparseAction.SumRows or SparseAction.ProductRows or
                SparseAction.SparseProduct or SparseAction.SparseAddProduct ?
                sourceColumns < 1 : sourceColumns != 0) ||
            action is SparseAction.SumRows or SparseAction.ProductRows && columns != 1 ||
            action is SparseAction.NormOne or SparseAction.NormTwo or SparseAction.Coalesce or
                SparseAction.Softmax or SparseAction.LogSoftmax or SparseAction.Mask or SparseAction.SumBackward && !coalesced ||
            action is SparseAction.Diagonals or SparseAction.ExpandRows or SparseAction.ExpandColumns or
                SparseAction.ExpandAll or SparseAction.HybridProduct or SparseAction.Resize or SparseAction.ResizeClear && coalesced ||
            !float.IsFinite(alpha) || !float.IsFinite(beta) ||
            action is not (SparseAction.AddProduct or SparseAction.SampledProduct or SparseAction.SparseAddProduct) &&
                (alpha != 1 || beta != 1))
            throw new InvalidDataException("Invalid sparse matrix operation.");
        Storage = storage;
        Action = action;
        Rows = rows;
        Columns = columns;
        Coalesced = coalesced;
        InferSize = inferSize;
        BlockRows = blockRows;
        BlockColumns = blockColumns;
        SourceColumns = sourceColumns;
        Alpha = alpha;
        Beta = beta;
    }

    public override bool Accepts(int inputs) => inputs == (Action switch
    {
        SparseAction.Construct => Storage == SparseStorage.Coo ? 2 : 3,
        SparseAction.GatherColumns or SparseAction.GatherRows => 3,
        SparseAction.BagGrad => 5,
        SparseAction.MaximumAdjoint or SparseAction.MinimumAdjoint => 4,
        SparseAction.Dense or SparseAction.Sum or SparseAction.FromDense or SparseAction.NormOne or
            SparseAction.NormTwo or SparseAction.Coalesce or SparseAction.Reflag or SparseAction.Softmax or
            SparseAction.LogSoftmax or SparseAction.ExpandRows or SparseAction.ExpandColumns or SparseAction.ExpandAll => 1,
        SparseAction.Resize or SparseAction.ResizeClear or SparseAction.SumRows or SparseAction.ProductRows or
            SparseAction.EmptyCoo or SparseAction.StoredCoordinates or SparseAction.StoredIndices or
            SparseAction.StoredOffsets or SparseAction.StoredValues => 1,
        SparseAction.AddProduct or SparseAction.SampledProduct or SparseAction.SparseAddProduct or
            SparseAction.SoftmaxGradient or SparseAction.LogSoftmaxGradient => 3,
        _ => 2
    });

    public bool Consumes(SparseMatrix source, int index = 0)
    {
        if ((uint)index >= RecordInputs || !source.ProducesRecords || Storage != source.Storage) return false;
        if ((IsField || IsExtremeAdjoint) && source.Action != SparseAction.Construct) return false;
        // The layout of a hybrid result has a dense inner dimension. Its
        // stored zeros and row count are not observable through a dense boundary.
        if ((source.IsIndexedGradient || source.Action is SparseAction.HybridProduct or SparseAction.EmptyCoo ||
            source.RecordInputs > 1) &&
            Action != SparseAction.Dense) return false;
        if (RecordInputs > 1)
        {
            if (!source.Coalesced) return false;
            return (Action, index) switch
            {
                (SparseAction.ResizeLike, 0) => source.Rows <= Rows && source.Columns <= Columns,
                (SparseAction.SparseProduct, 0) or (SparseAction.SparseAddProduct, 1)
                    => source.Rows == Rows && source.Columns == SourceColumns,
                (SparseAction.SparseProduct, 1) => source.Rows == SourceColumns && source.Columns == Columns,
                _ => source.Rows == Rows && source.Columns == Columns
            };
        }
        if (Action == SparseAction.ResizeClear) return true;
        if (Action == SparseAction.Resize) return Rows >= source.Rows && Columns >= source.Columns;
        if (Action is SparseAction.Mask or SparseAction.SumBackward or SparseAction.HybridProduct && !source.Coalesced)
            return false;
        int width = SourceColumns == 0 ? Columns : SourceColumns;
        return (Action is SparseAction.ExpandRows or SparseAction.ExpandAll ? 1 : Rows) == source.Rows &&
            (Action is SparseAction.ExpandColumns or SparseAction.ExpandAll ? 1 : width) == source.Columns &&
            (ProducesRecords || Coalesced == source.Coalesced);
    }
}
