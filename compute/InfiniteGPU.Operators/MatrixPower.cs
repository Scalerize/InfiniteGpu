using System.Numerics;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Exact integer exponent. Negative powers require a separately qualified solver.</summary>
public sealed record MatrixPower : PortableOperation
{
    public int Exponent { get; }
    public int Multiplications => Exponent < 2 ? 0 :
        BitOperations.Log2((uint)Exponent) + BitOperations.PopCount((uint)Exponent) - 1;

    public MatrixPower(long exponent) : base(OperationKind.MatrixPower)
    {
        if (exponent is < 0 or > int.MaxValue) throw new InvalidDataException("Unsupported matrix exponent.");
        Exponent = (int)exponent;
    }

    public override bool Accepts(int inputs) => inputs == 1;
}
