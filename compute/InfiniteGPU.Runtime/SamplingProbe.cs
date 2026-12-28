using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Separate calibration entries for each distribution and output type. Calibration
/// uses predictable public supports. Full non-degenerate draws are checked in the numerical suite.</summary>
internal static class SamplingProbe
{
    internal static ProbeKind Of(RandomSample op) => new(OperationKind.RandomSample, ScalarType.Float32, op.Type)
    {
        Distribution = op.Distribution, FixedShape = !op.Dimensions.IsEmpty
    };

    internal static IEnumerable<ProbeKind> Cases()
    {
        foreach (var distribution in new[] { SampleDistribution.Normal, SampleDistribution.Uniform })
        foreach (bool source in new[] { false, true })
            yield return new(OperationKind.RandomSample, ScalarType.Float32, ScalarType.Float32)
            { Distribution = distribution, FixedShape = source };
        foreach (var type in new[] { ScalarType.Float32, ScalarType.Bool, ScalarType.Int32, ScalarType.Int64 })
            yield return new(OperationKind.RandomSample, ScalarType.Float32, type)
            { Distribution = SampleDistribution.Bernoulli };
        foreach (var type in new[] { ScalarType.Int32, ScalarType.Int64 })
            yield return new(OperationKind.RandomSample, ScalarType.Float32, type)
            { Distribution = SampleDistribution.Categorical };
    }

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var shape = new long[] { side, side };
        var op = kind.Distribution switch
        {
            SampleDistribution.Normal => new RandomSample(kind.Distribution, kind.Output, 13, 1, 1e-10f,
                dimensions: kind.FixedShape ? shape : []),
            SampleDistribution.Uniform => new RandomSample(kind.Distribution, kind.Output, 13, 1,
                MathF.BitIncrement(1), dimensions: kind.FixedShape ? shape : []),
            SampleDistribution.Categorical => new RandomSample(kind.Distribution, kind.Output, 13, samples: side),
            SampleDistribution.Bernoulli => new RandomSample(kind.Distribution, kind.Output, 13),
            _ => throw new InvalidDataException()
        };
        return new TensorRegion([new(ScalarType.Float32, shape)], [new(op, [0])], [1], 16 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int side, int seed)
    {
        var op = (RandomSample)program.Steps[0].Operation;
        var values = new byte[program.Values[0].Bytes];
        var input = MemoryMarshal.Cast<byte, float>(values);
        var expected = new byte[program.Values[1].Bytes];
        if (op.Distribution == SampleDistribution.Categorical)
        {
            for (int row = 0; row < side; ++row)
            {
                int choice = (row + seed) % side;
                input[row * side + choice] = 1000;
                for (int col = 0; col < side; ++col) Set(expected, op.Type, row * side + col, choice);
            }
        }
        else if (op.Distribution == SampleDistribution.Bernoulli)
        {
            for (int i = 0; i < input.Length; ++i)
            {
                int value = (i + seed) & 1;
                input[i] = value;
                Set(expected, op.Type, i, value);
            }
        }
        else MemoryMarshal.Cast<byte, float>(expected).Fill(1f);
        return ([values], expected);
    }

    private static void Set(Span<byte> destination, ScalarType type, int index, int value)
    {
        switch (type)
        {
            case ScalarType.Float32: MemoryMarshal.Cast<byte, float>(destination)[index] = value; break;
            case ScalarType.Bool: destination[index] = (byte)value; break;
            case ScalarType.Int32: MemoryMarshal.Cast<byte, int>(destination)[index] = value; break;
            case ScalarType.Int64: MemoryMarshal.Cast<byte, long>(destination)[index] = value; break;
            default: throw new InvalidDataException();
        }
    }
}
