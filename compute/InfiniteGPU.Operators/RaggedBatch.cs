namespace InfiniteGPU.Compute.Operators;

public enum RaggedAction
{
    Padded, Masked, List, Buffer, Example, SelectGradient, ToPadded, Sizes, Strides, Offsets, Attention, SumGradient,
    JaggedAnchor, JaggedView, JaggedLengthsView, JaggedPadded, JaggedValues, JaggedOffsets, JaggedLengths
}

/// <summary>Contiguous rank-two FP32 sequences in one batch. The private
/// buffer holds widths, lengths and packed values, never host addresses.</summary>
public sealed record RaggedBatch : PortableOperation
{
    public RaggedAction Action { get; }
    public int Batch { get; }
    public int Width { get; }
    public int Capacity { get; }
    public int Extent { get; }
    public float Padding { get; }
    public int Index { get; }
    public bool IsJagged => Action is >= RaggedAction.JaggedAnchor;
    public bool IntegerMetadata => Action is RaggedAction.Sizes or RaggedAction.Strides or RaggedAction.Offsets or
        RaggedAction.JaggedLengths or RaggedAction.JaggedOffsets;
    public bool AssemblesJagged => Action is RaggedAction.JaggedView or RaggedAction.JaggedLengthsView or RaggedAction.JaggedPadded;
    public bool IsSource => Action is RaggedAction.Padded or RaggedAction.Masked or RaggedAction.List or
        RaggedAction.Buffer or RaggedAction.JaggedAnchor;
    public bool Packed => IsSource || AssemblesJagged ||
        Action is RaggedAction.Example or RaggedAction.SelectGradient or RaggedAction.SumGradient;
    public int PackedInput => AssemblesJagged ? 2 :
        Action is RaggedAction.Example or RaggedAction.SelectGradient or RaggedAction.Attention or
        RaggedAction.SumGradient ? 1 : 0;
    public bool NeedsBuffer(int port) => !IsSource && (port == PackedInput || Action == RaggedAction.SumGradient && port == 0);

    public RaggedBatch(RaggedAction action, int batch, int width, int capacity, int extent = 0,
        float padding = 0, int index = 0) : base(OperationKind.LinearAlgebra)
    {
        if (!Enum.IsDefined(action) || batch < 1 || width < 0 || capacity < 1 ||
            (long)capacity + batch + 1 > int.MaxValue / sizeof(float) || width > capacity ||
            action is RaggedAction.Padded or RaggedAction.Masked or RaggedAction.List or RaggedAction.Example or
                RaggedAction.ToPadded && width == 0 ||
            action == RaggedAction.Buffer && width != 0 ||
            action == RaggedAction.SumGradient && (width == 0 || capacity % width != 0) ||
            action == RaggedAction.JaggedAnchor && (width != 0 || capacity != 1) ||
            action is > RaggedAction.JaggedAnchor && (width == 0 || capacity % width != 0) ||
            (action == RaggedAction.ToPadded ? extent < 1 : extent != 0) ||
            !float.IsFinite(padding) || action != RaggedAction.ToPadded && padding != 0 ||
            (action == RaggedAction.SelectGradient ? (uint)index >= batch : index != 0))
            throw new InvalidDataException("Invalid nested batch descriptor.");
        Action = action;
        Batch = batch;
        Width = width;
        Capacity = capacity;
        Extent = extent;
        Padding = padding;
        Index = index;
    }

    public override bool Accepts(int inputs) => Action switch
    {
        RaggedAction.Padded or RaggedAction.Masked or RaggedAction.Example or
            RaggedAction.SelectGradient or RaggedAction.Attention or RaggedAction.SumGradient => inputs == 2,
        RaggedAction.List => inputs == Batch && Batch <= 64,
        RaggedAction.Buffer => inputs == 4,
        RaggedAction.JaggedView or RaggedAction.JaggedPadded => inputs == 3,
        RaggedAction.JaggedLengthsView => inputs == 4,
        _ => inputs == 1
    };

    public bool Consumes(RaggedBatch producer)
    {
        if (IsSource || !producer.Packed || IsJagged != producer.IsJagged || Batch != producer.Batch) return false;
        if (AssemblesJagged) return producer.Action == RaggedAction.JaggedAnchor;
        if (Action == RaggedAction.JaggedLengths && producer.Action != RaggedAction.JaggedLengthsView) return false;
        return Capacity == producer.Capacity && (Width == producer.Width ||
            producer.Width == 0 && Action is RaggedAction.ToPadded or RaggedAction.Example);
    }

    public bool AcceptsGradient(RaggedBatch gradient) => Action == RaggedAction.SumGradient &&
        gradient.IsSource && gradient.Width == 1 && gradient.Batch == Batch && gradient.Capacity == Capacity / Width;
}
