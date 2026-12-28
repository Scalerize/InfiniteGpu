using System.Numerics;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Terminal layouts that preserve the ordering and rank of the source API.</summary>
public enum SelectionView { Standard, CoordinateRows, InverseGrid, MaskGrid, CoordinateColumn, Consecutive }

/// <summary>A terminal selection with a data-dependent axis. The result length belongs to the call.</summary>
public sealed record DataSelection : PortableOperation
{
    public int? Axis { get; }
    public bool Sorted { get; }
    public int Projection { get; private init; }
    public bool CenterBoxes { get; }
    public DetectionInputs Parameters { get; }
    public SelectionView View { get; private init; }

    public static DataSelection Column(int projection)
    {
        if ((uint)projection >= 32) throw new ArgumentOutOfRangeException(nameof(projection));
        return new(OperationKind.NonZero) { Projection = projection, View = SelectionView.CoordinateColumn };
    }

    public static DataSelection Runs(int? axis, int projection)
    {
        if (projection is not (0 or 2 or 3)) throw new ArgumentOutOfRangeException(nameof(projection));
        return new(OperationKind.Unique, axis, false, projection) { View = SelectionView.Consecutive };
    }

    public static DataSelection ForView(OperationKind kind, SelectionView view)
    {
        int projection = (kind, view) switch
        {
            (OperationKind.NonZero, SelectionView.CoordinateRows) => 0,
            (OperationKind.Compress, SelectionView.MaskGrid) => 0,
            (OperationKind.Unique, SelectionView.InverseGrid) => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(view))
        };
        return new(kind, projection: projection) { View = view };
    }

    public DataSelection(OperationKind kind, int? axis = null, bool sorted = true, int projection = 0,
        bool centerBoxes = false, DetectionInputs parameters = DetectionInputs.None) : base(kind)
    {
        if (kind is not (OperationKind.NonZero or OperationKind.Compress or OperationKind.Unique or OperationKind.NonMaxSuppression) ||
            axis is < -32 or > 31 || axis.HasValue && kind is not (OperationKind.Compress or OperationKind.Unique) ||
            projection is < 0 or > 3 || (!sorted || projection != 0) && kind != OperationKind.Unique ||
            (uint)parameters > 7 || (centerBoxes || parameters != 0) && kind != OperationKind.NonMaxSuppression)
            throw new ArgumentOutOfRangeException(nameof(kind));
        Axis = axis;
        Sorted = sorted;
        Projection = projection;
        CenterBoxes = centerBoxes;
        Parameters = parameters;
    }

    public override bool Accepts(int inputs) => Kind switch
    {
        OperationKind.Compress => inputs == 2,
        OperationKind.NonMaxSuppression => inputs == 2 + BitOperations.PopCount((uint)Parameters),
        _ => inputs == 1
    };

    public bool Follows(DataSelection previous) => previous.Kind == Kind && previous.Projection < Projection &&
        (Kind == OperationKind.NonZero && View == SelectionView.CoordinateColumn && previous.View == View ||
         Kind == OperationKind.Unique && previous.Axis == Axis && previous.Sorted == Sorted &&
         (View == SelectionView.Consecutive) == (previous.View == SelectionView.Consecutive));
}

[Flags]
public enum DetectionInputs { None = 0, Limit = 1, Overlap = 2, Score = 4 }

/// <summary>Storage bounds shared by graph admission and executable selection regions.</summary>
public static class SelectionLimits
{
    public static long[] Coordinates(int rank, long elements) => [Math.Max(1, rank), elements];

    public static (long Count, long Boxes) Detections(long batches, long classes, long boxes, long limit)
    {
        long maximum = Math.Clamp(limit, 0, boxes);
        return (checked(batches * classes * maximum), maximum == 0 ? 0 : boxes);
    }

    public static long DetectionWorkspace(long count, long boxes) => checked(64 * boxes + 96 * count);

    public static long DistinctWorkspace(long size, long count, long sliceBytes) =>
        checked(size * 24 + count * 256 + sliceBytes * 2);

    public static double DistinctWork(long size, long count) => size * Math.Log2(Math.Max(2L, count));

    public static long[] Filtered(ReadOnlySpan<long> input, int axis, long count)
    {
        if (axis < 0) return [count];
        long[] shape = input.ToArray();
        shape[axis] = count;
        return shape;
    }
}
