namespace InfiniteGPU.Compute.Operators;

public enum PackedAction { Data, BatchSizes, Padded, Lengths, Gradient, Prune, RowMap }

/// <summary>FP32 sequence data and its independent index projection.
/// Only extents cross the contract. The original lengths or mask remain an input.</summary>
public sealed record PackedSequence : PortableOperation
{
    public PackedAction Action { get; }
    public int Batch { get; }
    public int Rows { get; }
    public int Time { get; }
    public int Steps { get; }
    public bool BatchFirst { get; }
    public float Padding { get; }
    public bool Packs => Action is PackedAction.Data or PackedAction.BatchSizes;
    public bool Prunes => Action is PackedAction.Prune or PackedAction.RowMap;
    public bool Metadata => Action is PackedAction.BatchSizes or PackedAction.Lengths or PackedAction.RowMap;

    public PackedSequence(PackedAction action, int batch, int rows, int time, int steps,
        bool batchFirst = false, float padding = 0) : base(OperationKind.LinearAlgebra)
    {
        if (!Enum.IsDefined(action) || batch is < 1 or > int.MaxValue / sizeof(long) || rows < 1 ||
            steps is < 1 or > int.MaxValue / sizeof(long) || time < steps ||
            !float.IsFinite(padding) || action != PackedAction.Padded && padding != 0 ||
            batchFirst && action is not (PackedAction.Data or PackedAction.BatchSizes) ||
            (action is PackedAction.Prune or PackedAction.RowMap
                ? rows > batch || time != 1
                : rows < (long)batch + steps - 1 || rows > (long)batch * steps ||
                    (long)batch * time > int.MaxValue / sizeof(float)))
            throw new InvalidDataException("Invalid dimensions for packed rows.");
        (Action, Batch, Rows, Time, Steps, BatchFirst, Padding) =
            (action, batch, rows, time, steps, batchFirst, padding);
    }

    public override bool Accepts(int inputs) => inputs == 2;
}
