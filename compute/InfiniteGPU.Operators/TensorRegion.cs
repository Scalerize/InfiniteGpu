namespace InfiniteGPU.Compute.Operators;

/// <summary>A rectangular slice in row-major storage. Each of Rows rows contributes
/// [Offset, Offset + Width) within Stride elements. Axes outside the cut are flattened,
/// so a fragment can be moved without materializing any per-element coordinates.</summary>
public readonly record struct TensorRegion
{
    public int Rows { get; }
    public int Stride { get; }
    public int Offset { get; }
    public int Width { get; }
    public int Storage => Rows * Stride;
    public int Elements => Rows * Width;

    public TensorRegion(int rows, int stride, int offset, int width)
    {
        if (rows < 1 || stride < 1 || width < 1 || offset < 0 || offset > stride - width ||
            (long)rows * stride > Array.MaxLength)
            throw new InvalidDataException("A tensor fragment is outside its storage.");
        Rows = rows;
        Stride = stride;
        Offset = offset;
        Width = width;
    }

    internal static TensorRegion Dense(int elements) => new(1, elements, 0, elements);

    /// <summary>Location of the next contiguous span within a packed tile.</summary>
    internal (int Start, int Length) Run(int position, int remaining)
    {
        if (position < 0 || remaining < 1 || position > Elements - remaining)
            throw new InvalidDataException("Invalid tensor tile bounds.");
        if (Width == Stride) return (position, remaining);
        var (row, column) = Math.DivRem(position, Width);
        return (row * Stride + Offset + column, Math.Min(Width - column, remaining));
    }
}
