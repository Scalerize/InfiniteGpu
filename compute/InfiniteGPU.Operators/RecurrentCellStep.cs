namespace InfiniteGPU.Compute.Operators;

/// <summary>Precomputed affine gates, or a cell derivative from preactivations or the saved gate buffer.</summary>
public enum CellVariant
{
    Gru, Lstm, GruGradient, LstmGradient, LstmGradientImpl, GruDifferentiable, LstmDifferentiable
}

/// <summary>One projection of a single gated cell. GRU gates are reset/update/new and LSTM gates are input/forget/candidate/output.</summary>
public sealed record RecurrentCellStep : PortableOperation
{
    public CellVariant Variant { get; }
    public int Projection { get; }
    public bool Gru => Variant is CellVariant.Gru or CellVariant.GruGradient or CellVariant.GruDifferentiable;
    public int Ports => Variant switch
    {
        CellVariant.Gru => 2,
        CellVariant.Lstm or CellVariant.LstmGradientImpl => 3,
        _ => 5
    };

    public RecurrentCellStep(CellVariant variant, int projection) : base(
        variant is CellVariant.Gru or CellVariant.Lstm ? OperationKind.CellUpdate : OperationKind.CellAdjoint)
    {
        if (!Enum.IsDefined(variant)) throw new ArgumentOutOfRangeException(nameof(variant));
        Variant = variant;
        if ((uint)projection >= Ports) throw new ArgumentOutOfRangeException(nameof(projection));
        Projection = projection;
    }

    public override bool Accepts(int inputs) => inputs == Variant switch
    {
        CellVariant.GruGradient => 2,
        CellVariant.GruDifferentiable => 6,
        CellVariant.LstmDifferentiable => 8,
        _ => 5
    };
}
