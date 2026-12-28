using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

public enum SampleDistribution { Uniform, Normal, Bernoulli, Categorical }

/// <summary>One random draw per output. A fixed-shape source uses the region anchor only
/// for placement. A like-source takes its shape from the incoming tensor.</summary>
public sealed record RandomSample : PortableOperation
{
    public SampleDistribution Distribution { get; }
    public ScalarType Type { get; }
    public float? Seed { get; }
    public float Location { get; }
    public float Parameter { get; }
    public int Samples { get; }
    public ImmutableArray<long> Dimensions { get; }

    public RandomSample(SampleDistribution distribution, ScalarType type, float? seed = null,
        float location = 0f, float parameter = 1f, int samples = 1, ReadOnlySpan<long> dimensions = default)
        : base(OperationKind.RandomSample)
    {
        if (seed is { } s && (!float.IsFinite(s) || s < 0 || s >= 4294967296f) ||
            !float.IsFinite(location) || !float.IsFinite(parameter) || samples < 1 || dimensions.Length > 16)
            throw Invalid();
        if (distribution != SampleDistribution.Categorical && samples != 1) throw Invalid();
        bool valid = distribution switch
        {
            SampleDistribution.Uniform => type == ScalarType.Float32 && parameter > location &&
                float.IsFinite(parameter - location),
            SampleDistribution.Normal => type == ScalarType.Float32 && parameter > 0,
            SampleDistribution.Bernoulli => dimensions.IsEmpty && location == 0 && parameter == 1 &&
                type is ScalarType.Float32 or ScalarType.Bool or ScalarType.Int32 or ScalarType.Int64,
            SampleDistribution.Categorical => dimensions.IsEmpty && location == 0 && parameter == 1 &&
                type is ScalarType.Int32 or ScalarType.Int64,
            _ => false
        };
        if (!valid) throw Invalid();
        long volume = 1;
        foreach (long size in dimensions)
        {
            if (size <= 0 || size > (int.MaxValue / sizeof(float)) / volume) throw Invalid();
            volume *= size;
        }
        Distribution = distribution;
        Type = type;
        Seed = seed;
        Location = location;
        Parameter = parameter;
        Samples = samples;
        Dimensions = [.. dimensions];
    }

    public override bool Accepts(int inputs) => inputs == 1;
    private static InvalidDataException Invalid() => new("Invalid random tensor distribution.");
}
