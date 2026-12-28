namespace InfiniteGPU.Compute.Operators;

public enum SampleLaw { Uniform, Gaussian, Integer, Cauchy, Geometric, Exponential, Bernoulli, FloatInteger, TensorInteger,
    LogNormal, Permutation, RandomActivation, RandomSlope, Multinomial, StandardGamma, Dirichlet, Poisson, Binomial }
public enum SampleInputs { Fixed, Like, Means, Deviations, Both, Probabilities, LikeProbabilities, LikeLimit }

/// <summary>Pure distribution transform from explicit independent CPU samples.
/// The last operand supplies random words. The caller retains the generator state.</summary>
public sealed record SampleTransform : PortableOperation
{
    public const int Resolution = 1 << 24;
    public const long WideResolution = 1L << 53;
    public SampleLaw Law { get; }
    public SampleInputs Source { get; }
    public ScalarType Type { get; }
    public float First { get; }
    public float Second { get; }
    public int Parameters => Source switch
    {
        SampleInputs.Fixed => 0,
        SampleInputs.Both or SampleInputs.LikeProbabilities or SampleInputs.LikeLimit => 2,
        _ => 1
    };

    public const int MaximumPermutation = 256;
    public const int MaximumLogNormals = 3840;
    public bool Wide => Law is SampleLaw.Cauchy or SampleLaw.Exponential or SampleLaw.Geometric or SampleLaw.LogNormal or
        SampleLaw.RandomActivation or SampleLaw.RandomSlope or SampleLaw.Multinomial or
        SampleLaw.StandardGamma or SampleLaw.Dirichlet or SampleLaw.Poisson or SampleLaw.Binomial ||
        Law == SampleLaw.Bernoulli && Source == SampleInputs.Like;

    public SampleTransform(SampleLaw law, SampleInputs source, ScalarType type, float first, float second)
        : base(OperationKind.RandomSample)
    {
        if (!Enum.IsDefined(law) || !Enum.IsDefined(source) ||
            !float.IsFinite(first) || !float.IsFinite(second) ||
            type != ScalarType.Float32 && !(law is SampleLaw.Integer or SampleLaw.Permutation or SampleLaw.Multinomial &&
                type == ScalarType.Int64) ||
            law == SampleLaw.Multinomial && (source != SampleInputs.Like || type != ScalarType.Int64 ||
                first is < 2 or > 4096 || first != MathF.Truncate(first) || second != 0) ||
            law is SampleLaw.StandardGamma or SampleLaw.Dirichlet or SampleLaw.Binomial or SampleLaw.Poisson &&
                (source != (law == SampleLaw.Binomial ? SampleInputs.Both : SampleInputs.Like) || first != 0 || second != 0) ||
            law == SampleLaw.Permutation && (source != SampleInputs.Fixed || type != ScalarType.Int64 || first != 0 || second != 0) ||
            law is SampleLaw.RandomActivation or SampleLaw.RandomSlope &&
                (source != SampleInputs.Both || first > second || first < 0 || second > 1) ||
            law == SampleLaw.LogNormal && (source != SampleInputs.Like || second <= 0) ||
            law is SampleLaw.Uniform or SampleLaw.Integer && source is not (SampleInputs.Fixed or SampleInputs.Like) ||
            law == SampleLaw.Bernoulli && (source is not (SampleInputs.Probabilities or
                SampleInputs.LikeProbabilities or SampleInputs.Like) || second != 0 ||
                first is < 0 or > 1 || source != SampleInputs.Like && first != 0) ||
            law is SampleLaw.Cauchy or SampleLaw.Geometric or SampleLaw.Exponential or
                SampleLaw.FloatInteger && source != SampleInputs.Like ||
            law == SampleLaw.Cauchy && second <= 0 ||
            law == SampleLaw.Geometric && (first is <= 0 or >= 1 || second != 0) ||
            law == SampleLaw.Exponential && (first <= 0 || second != 0) ||
            law == SampleLaw.FloatInteger && (first != 0 || second != 0) ||
            law == SampleLaw.TensorInteger && (source != SampleInputs.LikeLimit || first != 0 || second != 0) ||
            law == SampleLaw.Gaussian && source is SampleInputs.Probabilities or SampleInputs.LikeProbabilities or SampleInputs.LikeLimit ||
            law == SampleLaw.Gaussian && (second < 0 ||
                source is SampleInputs.Means or SampleInputs.Both && first != 0 ||
                source is SampleInputs.Deviations or SampleInputs.Both && second != 1) ||
            law == SampleLaw.Uniform && (second < first || !float.IsFinite(second - first)) ||
            law == SampleLaw.Integer && (Math.Abs(first) > Resolution || Math.Abs(second) > Resolution ||
                first != MathF.Truncate(first) || second != MathF.Truncate(second) ||
                second <= first || (long)second - (long)first > Resolution ||
                !int.IsPow2((int)second - (int)first)))
            throw new InvalidDataException("Invalid distribution transform.");
        Law = law;
        Source = source;
        Type = type;
        First = first;
        Second = second;
    }

    public override bool Accepts(int inputs) => inputs == Parameters + 1;
}
