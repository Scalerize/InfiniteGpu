namespace InfiniteGPU.Compute.Operators;

/// <summary>Channel-first extraction of image patches or overlap-add reconstruction.
/// Within each column the patch varies by channel, row and then column.</summary>
public sealed record ImageColumns : PortableOperation
{
    public PoolAxis Rows { get; }
    public PoolAxis Columns { get; }
    public long Height { get; }
    public long Width { get; }
    public bool Fold => Kind == OperationKind.Col2Im;
    public long Area => Rows.Kernel * Columns.Kernel;

    public ImageColumns(OperationKind kind, ReadOnlySpan<long> kernel, ReadOnlySpan<long> stride,
        ReadOnlySpan<long> dilation, ReadOnlySpan<long> padding, ReadOnlySpan<long> image = default) : base(kind)
    {
        if (kind is not (OperationKind.Im2Col or OperationKind.Col2Im) || kernel.Length != 2 ||
            stride.Length != 2 || dilation.Length != 2 || padding.Length is not (2 or 4) ||
            (Fold ? image.Length != 2 : !image.IsEmpty))
            throw new InvalidDataException("A patch projection requires exactly two spatial axes.");
        Rows = Axis(kernel[0], stride[0], dilation[0], padding[0], padding[^2]);
        Columns = Axis(kernel[1], stride[1], dilation[1], padding[1], padding[^1]);
        if (Fold)
        {
            if (image[0] is < 1 or > int.MaxValue || image[1] is < 1 or > int.MaxValue)
                throw new InvalidDataException("Invalid target image size.");
            Height = image[0];
            Width = image[1];
        }
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public (long Rows, long Columns) Grid(long height, long width) =>
        (Positions(Rows, height), Positions(Columns, width));

    private static long Positions(PoolAxis axis, long length) =>
        new WindowAxis(axis.Stride, axis.Dilation, axis.Before, axis.After)
            .Output(length, axis.Kernel, PaddingMode.Explicit);

    private static PoolAxis Axis(long size, long stride, long dilation, long before, long after)
    {
        if (size is < 1 or > int.MaxValue || stride is < 1 or > int.MaxValue || dilation is < 1 or > int.MaxValue ||
            before is < 0 or > int.MaxValue || after is < 0 or > int.MaxValue ||
            (size - 1) * dilation >= int.MaxValue)
            throw new InvalidDataException("Invalid patch window parameters.");
        return new(size, stride, before, after, dilation);
    }
}
