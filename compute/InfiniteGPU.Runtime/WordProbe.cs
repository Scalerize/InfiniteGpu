using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Distribution checks use synthetic words only, never the active model's stream.</summary>
internal static class WordProbe
{
    internal static ProbeKind Of(SampleTransform op) =>
        new(OperationKind.RandomSample, op.Wide ? ScalarType.Int64 : ScalarType.Int32, op.Type)
            { WordLaw = op.Law, WordSource = op.Source };

    internal static IEnumerable<ProbeKind> Cases()
    {
        foreach (var source in new[] { SampleInputs.Fixed, SampleInputs.Like, SampleInputs.Means,
            SampleInputs.Deviations, SampleInputs.Both })
        {
            yield return Of(new(SampleLaw.Gaussian, source, ScalarType.Float32, 0, 1));
            if (source is not (SampleInputs.Fixed or SampleInputs.Like)) continue;
            yield return Of(new(SampleLaw.Uniform, source, ScalarType.Float32, -1, 3));
            yield return Of(new(SampleLaw.Integer, source, ScalarType.Float32, -3, 5));
            yield return Of(new(SampleLaw.Integer, source, ScalarType.Int64, -3, 5));
        }
        foreach (var op in Extended()) yield return Of(op);
    }

    private static IEnumerable<SampleTransform> Extended()
    {
        yield return new(SampleLaw.Multinomial, SampleInputs.Like, ScalarType.Int64, 4, 0);
        yield return new(SampleLaw.Binomial, SampleInputs.Both, ScalarType.Float32, 0, 0);
        yield return new(SampleLaw.Poisson, SampleInputs.Like, ScalarType.Float32, 0, 0);
        yield return new(SampleLaw.StandardGamma, SampleInputs.Like, ScalarType.Float32, 0, 0);
        yield return new(SampleLaw.Dirichlet, SampleInputs.Like, ScalarType.Float32, 0, 0);
        yield return new(SampleLaw.Bernoulli, SampleInputs.Like, ScalarType.Float32, .375f, 0);
        yield return new(SampleLaw.Bernoulli, SampleInputs.Probabilities, ScalarType.Float32, 0, 0);
        yield return new(SampleLaw.Bernoulli, SampleInputs.LikeProbabilities, ScalarType.Float32, 0, 0);
        yield return new(SampleLaw.Geometric, SampleInputs.Like, ScalarType.Float32, .25f, 0);
        yield return new(SampleLaw.Exponential, SampleInputs.Like, ScalarType.Float32, 2, 0);
        yield return new(SampleLaw.Cauchy, SampleInputs.Like, ScalarType.Float32, 1, .5f);
        yield return new(SampleLaw.TensorInteger, SampleInputs.LikeLimit, ScalarType.Float32, 0, 0);
        yield return new(SampleLaw.RandomActivation, SampleInputs.Both, ScalarType.Float32, .125f, .5f);
        yield return new(SampleLaw.RandomSlope, SampleInputs.Both, ScalarType.Float32, .125f, .5f);
        yield return new(SampleLaw.Permutation, SampleInputs.Fixed, ScalarType.Int64, 0, 0);
        yield return new(SampleLaw.LogNormal, SampleInputs.Like, ScalarType.Float32, .25f, .75f);
        yield return new(SampleLaw.FloatInteger, SampleInputs.Like, ScalarType.Float32, 0, 0);
    }

    internal static TensorRegion Build(ProbeKind kind, int side)
    {
        var op = kind.WordLaw switch
        {
            SampleLaw.Gaussian => new SampleTransform(SampleLaw.Gaussian, kind.WordSource, kind.Output, 0, 1),
            SampleLaw.Uniform => new SampleTransform(SampleLaw.Uniform, kind.WordSource, kind.Output, -1, 3),
            SampleLaw.Integer => new SampleTransform(SampleLaw.Integer, kind.WordSource, kind.Output, -3, 5),
            _ => Extended().Single(s => Of(s) == kind)
        };
        if (op.Law >= SampleLaw.Multinomial)
        {
            int rows = Math.Min(32,side);
            TensorSpec[] args = [.. Enumerable.Repeat(new TensorSpec(ScalarType.Float32, [rows,8]), op.Parameters),
                new(ScalarType.Int64, op.Law == SampleLaw.Multinomial ? [rows,(long)op.First] :
                    [DrawReservation.Words(op.Law,rows*8)])];
            return new(args, [new(op,[.. Enumerable.Range(0,args.Length)])], [args.Length], 1 << 20);
        }
        long[] shape = op.Law == SampleLaw.Permutation ? [Math.Min(side * 2, SampleTransform.MaximumPermutation)] :
            [op.Law == SampleLaw.LogNormal ? Math.Min(side, SampleTransform.MaximumLogNormals / 16) : side, 16];
        TensorSpec[] inputs = [.. Enumerable.Repeat(new TensorSpec(op.Type, shape), op.Parameters),
            new(kind.Type, shape)];
        if (op.Source == SampleInputs.LikeLimit) inputs[1] = new(ScalarType.Int64, []);
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 1 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var op = (SampleTransform)program.Steps[0].Operation;
        var data = program.Values.Take(program.InputCount).Select(spec => new byte[spec.Bytes]).ToArray();
        byte[] expected = new byte[program.Values[^1].Bytes];
        var words = MemoryMarshal.Cast<byte, int>(data[^1]);
        var floats = MemoryMarshal.Cast<byte, float>(expected);
        if (op.Law >= SampleLaw.Multinomial)
        {
            MemoryMarshal.Cast<byte,float>(data[0]).Fill(1f);
            if (op.Law == SampleLaw.Binomial) MemoryMarshal.Cast<byte,float>(data[1]).Fill(.25f);
            if (op.Law is SampleLaw.StandardGamma or SampleLaw.Dirichlet)
            {
                var accepted = MemoryMarshal.Cast<byte,double>(data[^1]);
                for (int i = 2; i < accepted.Length; i += 3) accepted[i] = .5;
                floats.Fill(op.Law == SampleLaw.StandardGamma ? 1f-1f/3f : .125f);
            }
            if (op.Law == SampleLaw.Multinomial)
            {
                var draws = MemoryMarshal.Cast<byte,long>(data[^1]);
                var selected = MemoryMarshal.Cast<byte,long>(expected);
                for (int i = 0; i < draws.Length; ++i)
                {
                    selected[i] = (i + seed) & 7;
                    draws[i] = (2 * selected[i] + 1) << 49;
                }
            }
            return (data,expected);
        }
        if (op.Law is SampleLaw.RandomActivation or SampleLaw.RandomSlope)
        {
            var samples = MemoryMarshal.Cast<byte,long>(data[^1]);
            var x = MemoryMarshal.Cast<byte,float>(data[0]);
            int next = 0;
            for (int i = 0; i < x.Length; ++i)
            {
                x[i] = i % 9 - 5;
                float slope = 1;
                if (x[i] <= 0)
                {
                    int numerator = (i + seed) & 63;
                    slope = .125f + .375f * numerator / 64;
                    samples[next++] = (long)numerator << 47;
                }
                floats[i] = op.Law == SampleLaw.RandomSlope ? slope : x[i] * slope;
            }
            return (data, expected);
        }
        if (op.Law == SampleLaw.Permutation)
        {
            // Choosing the very last remaining position each time rotates by one.
            var order = MemoryMarshal.Cast<byte, long>(expected);
            for (int i = 0; i < words.Length; ++i)
            {
                words[i] = words.Length - i - 1;
                order[i] = i == 0 ? words.Length - 1 : i - 1;
            }
            return (data, expected);
        }
        if (op.Law == SampleLaw.LogNormal)
        {
            var normals = MemoryMarshal.Cast<byte, double>(data[^1]);
            for (int i = 0; i < normals.Length; ++i)
            {
                double z = ((i + seed) % 17 - 8) * .125;
                normals[i] = z;
                floats[i] = (float)Math.Exp(.25 + .75 * z);
            }
            return (data, expected);
        }
        if (op.Law >= SampleLaw.Cauchy)
        {
            if (op.Source == SampleInputs.LikeLimit) MemoryMarshal.Cast<byte, long>(data[1])[0] = 8;
            for (int i = 0; i < floats.Length; ++i)
            {
                // Odd numerators stay away from singular endpoints and exact log ties.
                double u = (1 + 2 * ((i + seed) & 31)) / 64d;
                if (op.Wide) MemoryMarshal.Cast<byte, long>(data[^1])[i] = (long)(u * SampleTransform.WideResolution);
                else words[i] = (int)(u * SampleTransform.Resolution) + (i & 7);
                double probability = op.First;
                if (op.Source is SampleInputs.Probabilities or SampleInputs.LikeProbabilities)
                {
                    probability = ((3 * i + seed) & 7) / 8d;
                    MemoryMarshal.Cast<byte, float>(data[^2])[i] = (float)probability;
                }
                floats[i] = op.Law switch
                {
                    SampleLaw.Bernoulli => u < probability ? 1f : 0f,
                    SampleLaw.Cauchy => (float)(1 - .5 * Math.Tan(Math.PI * (.5 - u))),
                    SampleLaw.Exponential => (float)(-.5 * Math.Log(1d - u)),
                    SampleLaw.Geometric => (float)Math.Ceiling(Math.Log(u, .75)),
                    SampleLaw.TensorInteger => words[i] % 8,
                    SampleLaw.FloatInteger => words[i],
                    _ => throw new InvalidDataException("Unknown sample probe.")
                };
            }
            return (data, expected);
        }
        var longs = MemoryMarshal.Cast<byte, long>(expected);
        if (op.Source is SampleInputs.Means or SampleInputs.Both)
            MemoryMarshal.Cast<byte, float>(data[0]).Fill(2f);
        if (op.Source is SampleInputs.Deviations or SampleInputs.Both)
            MemoryMarshal.Cast<byte, float>(data[^2]).Fill(.5f);
        for (int i = 0; i < words.Length; ++i)
            words[i] = (i * 73 + (seed & 31)) * 157 & (SampleTransform.Resolution - 1);
        for (int i = 0; i < words.Length; i++)
        {
            if (op.Law == SampleLaw.Gaussian)
            {
                int a = i & ~8;
                double r = Math.Sqrt(-2d * Math.Log(1d - (double)words[a] / SampleTransform.Resolution));
                double theta = Math.Tau * words[a + 8] / SampleTransform.Resolution;
                double z = r * ((i & 8) == 0 ? Math.Cos(theta) : Math.Sin(theta));
                floats[i] = (float)(z * (op.Source is SampleInputs.Deviations or SampleInputs.Both ? .5 : 1)
                    + (op.Source is SampleInputs.Means or SampleInputs.Both ? 2 : 0));
            }
            else if (op.Law == SampleLaw.Uniform) floats[i] = 4f * words[i] / SampleTransform.Resolution - 1f;
            else if (op.Type == ScalarType.Int64) longs[i] = words[i] % 8 - 3;
            else floats[i] = words[i] % 8 - 3;
        }
        return (data, expected);
    }
}
