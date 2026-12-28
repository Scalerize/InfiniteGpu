namespace InfiniteGPU.Compute.Operators;

/// <summary>Single forward-direction IFCO LSTM with implicit recomputation of the
/// gates. Result order is X, h0, c0, Wi, Wh, bi and bh. No native workspace is a port.</summary>
public sealed record RecurrentAdjoint : PortableOperation
{
    public const int Ports = 7;
    public const int Operands = 10;
    public int Projection { get; }

    public RecurrentAdjoint(int projection) : base(OperationKind.RecurrentGradient)
    {
        if ((uint)projection >= Ports) throw new ArgumentOutOfRangeException(nameof(projection));
        Projection = projection;
    }

    public override bool Accepts(int inputs) => inputs == Operands;
}
