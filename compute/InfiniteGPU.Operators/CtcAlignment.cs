using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

public enum CtcPort { Loss, NegativeLogLikelihood, LogAlpha, Gradient, PackedLoss, PackedGradient }

/// <summary>Connectionist temporal classification with dense padded targets and explicit blank symbol.</summary>
public sealed record CtcAlignment : PortableOperation
{
    public CtcPort Port { get; }
    public int Blank { get; }
    public LossReduction Reduction { get; }
    public bool ZeroInfinity { get; }
    public ImmutableArray<long> InputLengths { get; }
    public ImmutableArray<long> TargetLengths { get; }
    public bool LengthTensors => InputLengths.IsEmpty;
    public bool Gradient => Port == CtcPort.Gradient;
    public bool Packed => Port is CtcPort.PackedLoss or CtcPort.PackedGradient;

    public CtcAlignment(CtcPort port, int blank, LossReduction reduction, bool zeroInfinity,
        ReadOnlySpan<long> inputLengths = default, ReadOnlySpan<long> targetLengths = default)
        : base(port is CtcPort.Gradient or CtcPort.PackedGradient ? OperationKind.CtcGradient : OperationKind.CtcLoss)
    {
        if (!Enum.IsDefined(port) || !Enum.IsDefined(reduction) || blank < 0 ||
            port is CtcPort.PackedLoss or CtcPort.PackedGradient && blank != 0 ||
            port != CtcPort.Loss && reduction != LossReduction.None ||
            inputLengths.Length != targetLengths.Length || inputLengths.Length > 32 ||
            inputLengths.ContainsAnyExceptInRange(1L, int.MaxValue) ||
            targetLengths.ContainsAnyExceptInRange(0L, int.MaxValue))
            throw new InvalidDataException("Invalid CTC parameters.");
        (Port, Blank, Reduction, ZeroInfinity) = (port, blank, reduction, zeroInfinity);
        InputLengths = [.. inputLengths];
        TargetLengths = [.. targetLengths];
    }

    public override bool Accepts(int inputs) => inputs == (Gradient ? 5 : 2) + (LengthTensors ? 2 : 0);
}
