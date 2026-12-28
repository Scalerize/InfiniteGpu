namespace InfiniteGPU.Compute.Operators;

public enum OptimizerFamily { Sgd, Adam, AdamW, Adagrad }

/// <summary>One tensor of a functional optimizer update. A step counter belongs to the caller.</summary>
public sealed record OptimizerProjection : PortableOperation
{
    public OptimizerFamily Family { get; }
    public int Projection { get; }
    public bool TensorRate { get; }
    public float Rate { get; }
    public float WeightDecay { get; }
    public float Momentum { get; }
    public float Dampening { get; }
    public float Epsilon { get; }
    public bool Maximize { get; }
    public bool FirstStep { get; }
    public bool Nesterov { get; }
    public float Beta1 { get; }
    public float Beta2 { get; }
    public float RateDecay { get; }
    public int Parameters => Family switch { OptimizerFamily.Sgd => 3, OptimizerFamily.Adagrad => 4, _ => 6 };
    public int Ports => PortCount(Family, TensorRate);
    public static int PortCount(OptimizerFamily family, bool tensorRate) => family switch
    {
        OptimizerFamily.Sgd => 3,
        OptimizerFamily.Adagrad => tensorRate ? 3 : 4,
        OptimizerFamily.Adam or OptimizerFamily.AdamW => 5,
        _ => throw new InvalidDataException("Unknown optimizer.")
    };

    public OptimizerProjection(OptimizerFamily family, int projection, bool tensorRate, float rate, float weightDecay,
        float momentum, float dampening, float epsilon, bool maximize, bool firstStep, bool nesterov,
        float beta1, float beta2, float rateDecay) : base(OperationKind.OptimizerStep)
    {
        if ((uint)projection >= PortCount(family, tensorRate) || !Finite(rate) || tensorRate && rate != 0 ||
            !Finite(weightDecay) || !Finite(momentum) || !Finite(dampening) || !Finite(epsilon) ||
            !Finite(rateDecay) || !Finite(beta1) || !Finite(beta2))
            throw Invalid();
        if (family == OptimizerFamily.Sgd)
        {
            if (momentum <= 0 || dampening > 1 || nesterov && dampening != 0 ||
                epsilon != 0 || beta1 != 0 || beta2 != 0 || rateDecay != 0) throw Invalid();
        }
        else
        {
            if (firstStep || nesterov || momentum != 0 || dampening != 0 || epsilon <= 0)
                throw Invalid();
            if (family == OptimizerFamily.Adagrad ? beta1 != 0 || beta2 != 0 :
                rateDecay != 0 || beta1 >= 1 || beta2 >= 1) throw Invalid();
        }
        (Family, Projection, TensorRate, Rate, WeightDecay) = (family, projection, tensorRate, rate, weightDecay);
        (Momentum, Dampening, Epsilon, Maximize, FirstStep) = (momentum, dampening, epsilon, maximize, firstStep);
        (Nesterov, Beta1, Beta2, RateDecay) = (nesterov, beta1, beta2, rateDecay);
        static bool Finite(float value) => float.IsFinite(value) && value >= 0;
        static InvalidDataException Invalid() => new("Invalid optimizer coefficients or state projection.");
    }

    public override bool Accepts(int inputs) => inputs == Parameters + (TensorRate ? 1 : 0);

    public bool Follows(OptimizerProjection prior) => Projection > prior.Projection &&
        Family == prior.Family && TensorRate == prior.TensorRate && Rate == prior.Rate &&
        WeightDecay == prior.WeightDecay && Momentum == prior.Momentum && Dampening == prior.Dampening &&
        Epsilon == prior.Epsilon && Maximize == prior.Maximize && FirstStep == prior.FirstStep &&
        Nesterov == prior.Nesterov && Beta1 == prior.Beta1 && Beta2 == prior.Beta2 && RateDecay == prior.RateDecay;
}
