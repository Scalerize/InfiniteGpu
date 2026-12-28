namespace InfiniteGPU.Compute.Operators;

public enum SparseIndexFunction { CompressRows, ExpandRows, Strides, Offsets, Pad, RemovePadding }

/// <summary>Dense ports for index transformations. No sparse storage pointer
/// crosses the process boundary. A padded or flattened output has a fixed extent.</summary>
public sealed record SparseIndexTransform : PortableOperation
{
    public SparseIndexFunction Function { get; }
    public int Extent { get; }
    public bool Int32 { get; }
    public bool Transpose { get; }
    public float Padding { get; }

    public SparseIndexTransform(SparseIndexFunction function, int extent = 0, bool int32 = false,
        bool transpose = false, float padding = 0) : base(function switch
        {
            SparseIndexFunction.Pad or SparseIndexFunction.RemovePadding => OperationKind.PadSequence,
            SparseIndexFunction.Strides or SparseIndexFunction.Offsets => OperationKind.Shape,
            _ => OperationKind.LinearAlgebra
        })
    {
        bool needsExtent = function is SparseIndexFunction.CompressRows or SparseIndexFunction.Pad or SparseIndexFunction.RemovePadding;
        if (!Enum.IsDefined(function) || (needsExtent ? extent <= 0 : extent != 0) ||
            int32 && function is not (SparseIndexFunction.CompressRows or SparseIndexFunction.ExpandRows) ||
            transpose && function != SparseIndexFunction.ExpandRows || !float.IsFinite(padding) ||
            function != SparseIndexFunction.Pad && BitConverter.SingleToInt32Bits(padding) != 0)
            throw new InvalidDataException("Invalid sparse index options.");
        Function = function;
        Extent = extent;
        Int32 = int32;
        Transpose = transpose;
        Padding = padding;
    }

    public override bool Accepts(int inputs) => inputs == (Function is SparseIndexFunction.CompressRows or
        SparseIndexFunction.Strides or SparseIndexFunction.Offsets ? 1 : 2);
}
