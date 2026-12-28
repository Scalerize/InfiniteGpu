using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Bounds and transforms for variable-width CPU random streams.
/// No generator or raw pointer crosses the region boundary.</summary>
public static class DrawReservation
{
    private const float NormalFloor = 1.17549435e-38f;
    private const double Unit = 1d / SampleTransform.WideResolution;

    public static int Words(SampleLaw law, int elements) => law switch
    {
        SampleLaw.StandardGamma or SampleLaw.Dirichlet when elements is >= 1 and <= 256 => 3 * elements,
        SampleLaw.Binomial or SampleLaw.Poisson when elements is >= 1 and <= 65536 => 8 * elements + 32,
        _ => throw Invalid()
    };

    internal static TensorSpec Shape(SampleTransform op, TensorSpec[] inputs)
    {
        if (inputs[0].Type != ScalarType.Float32 || inputs[0].VariableAxis != null ||
            inputs[^1].Type != ScalarType.Int64 || inputs[0].Dimensions.Length > 8 ||
            op.Law == SampleLaw.Binomial && !inputs[0].Matches(inputs[1])) throw Invalid();
        var dims = inputs[0].Dimensions;
        if (op.Law == SampleLaw.Multinomial)
        {
            if (dims.Length is not (1 or 2) || dims[^1] > 4096 ||
                inputs[^1].Dimensions.Length != dims.Length || inputs[^1].Dimensions[^1] != (int)op.First ||
                dims.Length == 2 && dims[0] != inputs[^1].Dimensions[0]) throw Invalid();
            return inputs[^1];
        }
        if (op.Law == SampleLaw.Dirichlet && dims.IsEmpty ||
            inputs[^1].Dimensions is not [var length] || length != Words(op.Law, checked((int)(inputs[0].Bytes / 4))))
            throw Invalid();
        return inputs[0];
    }

    public static void Validate(SampleLaw law, ReadOnlySpan<float> input, ReadOnlySpan<float> probability,
        int width, CancellationToken token)
    {
        if (law == SampleLaw.Binomial && input.Length != probability.Length) throw Invalid();
        float sum = 0;
        for (int i = 0; i < input.Length; ++i)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            var value = input[i];
            if (!float.IsFinite(value)) throw Invalid();
            switch (law)
            {
                case SampleLaw.StandardGamma or SampleLaw.Dirichlet:
                    if (value is < .125f or > 1024) throw Invalid();
                    break;
                case SampleLaw.Poisson:
                    if (value is < 0 or > 4) throw Invalid();
                    break;
                case SampleLaw.Binomial:
                    if (value is < 0 or > 8 || value != MathF.Truncate(value) ||
                        !(probability[i] >= 0 && probability[i] <= 1)) throw Invalid();
                    break;
                case SampleLaw.Multinomial:
                    if (value < 0 || width < 1) throw Invalid();
                    sum += value;
                    if ((i + 1) % width != 0) break;
                    if (sum <= 0 || !float.IsFinite(sum)) throw Invalid();
                    sum = 0;
                    break;
                default: throw Invalid();
            }
        }
    }

    // One trace is generated on a clone and only its consumed prefix is
    // committed. The same inverse-CDF stopping rule is used during execution.
    public static int CountEvents(SampleLaw law, ReadOnlySpan<float> input, ReadOnlySpan<float> probability,
        ReadOnlySpan<long> words, Span<float> output, CancellationToken token)
    {
        int position = 0;
        if (law is not (SampleLaw.Binomial or SampleLaw.Poisson) ||
            law == SampleLaw.Binomial && probability.Length != input.Length ||
            !output.IsEmpty && output.Length != input.Length) throw Invalid();
        for (int i = 0; i < input.Length; ++i)
        {
            if ((i & 1023) == 0) token.ThrowIfCancellationRequested();
            int events = 0;
            if (law == SampleLaw.Poisson)
            {
                if (input[i] != 0)
                {
                    double stop = Math.Exp(-input[i]), product = 1;
                    while ((product *= Uniform(words,position++)) > stop) ++events;
                }
            }
            else
            {
                float p = Math.Min(probability[i], 1 - probability[i]);
                if (input[i] != 0 && p > 0)
                {
                    double failures = double.LogP1(-p), remaining = input[i];
                    do
                    {
                        remaining -= Math.Ceiling(Math.Log(Uniform(words,position++)) / failures);
                        if (remaining < 0) break;
                        ++events;
                    } while (true);
                }
                if (probability[i] > .5f) events = (int)input[i] - events;
            }
            if (!output.IsEmpty) output[i] = events;
        }
        return position;
    }

    private static double Uniform(ReadOnlySpan<long> words, int i)
    {
        if ((uint)i >= words.Length || (ulong)words[i] >= SampleTransform.WideResolution) throw Invalid();
        return words[i] * Unit;
    }

    // Marsaglia and Tsang (2000). Store just the accepted proposal and
    // the two uniforms. Rejected proposals affect only the source generator.
    public static void ProposeGamma(float concentration, bool dirichlet, Span<double> proposal, Func<bool,double> next)
    {
        if (proposal.Length != 3 || !(concentration >= .125f && concentration <= 1024)) throw Invalid();
        proposal[0] = concentration < 1 ? next(false) : 0;
        double d = Offset(concentration,dirichlet);
        for (int attempt = 0; attempt < 32; ++attempt)
        {
            proposal[1] = next(true);
            double root = 1 + proposal[1] * (1 / Math.Sqrt(9*d));
            if (root <= 0) continue;
            proposal[2] = next(false);
            if (Accept(d,proposal[1],1-proposal[2],root*root*root)) return;
        }
        throw Invalid();
    }

    private static double Offset(float concentration, bool dirichlet)
    {
        const float third = 1f/3f;
        int boost = concentration < 1 ? 1 : 0;
        return dirichlet ? (double)concentration + boost - third : concentration + boost - third;
    }

    private static bool Accept(double d, double normal, double u, double volume)
    {
        double square = normal * normal;
        return u < 1 - .0331f * square * square ||
            Math.Log(u) < .5 * square + d * (1 - volume + Math.Log(volume));
    }

    private static double Gamma(float a, bool dirichlet, ReadOnlySpan<double> words)
    {
        double d = Offset(a,dirichlet), normal = words[1];
        double root = 1 + normal * (1 / Math.Sqrt(9*d)), volume = root * root * root;
        if (!(words[2] >= 0 && words[2] < 1 && words[0] >= 0 && words[0] < 1 && root > 0 &&
            double.IsFinite(volume) && (a < 1 || words[0] == 0) && Accept(d,normal,1-words[2],volume))) throw Invalid();
        double gain = a < 1 ? Math.Pow(1-words[0],dirichlet ? 1d/a : 1f/a) : 1;
        return gain * d * volume;
    }

    internal static void Transform(SampleTransform op, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data, Span<byte> result,
        CancellationToken token)
    {
        var dims = inputs[0].Dimensions;
        int width = dims.IsEmpty ? 1 : (int)dims[^1];
        var values = MemoryMarshal.Cast<byte,float>(data[0].Span);
        var probability = op.Law == SampleLaw.Binomial ? MemoryMarshal.Cast<byte,float>(data[1].Span) : default;
        var raw = data[^1].Span;
        var words = MemoryMarshal.Cast<byte,long>(raw);
        var output = MemoryMarshal.Cast<byte,float>(result);
        Validate(op.Law,values,probability,width,token);
        if (op.Law is SampleLaw.Poisson or SampleLaw.Binomial)
        {
            int stop = CountEvents(op.Law,values,probability,words,output,token);
            if (words[stop..].ContainsAnyExcept(0L)) throw Invalid();
            return;
        }
        if (op.Law == SampleLaw.Multinomial)
        {
            var indices = MemoryMarshal.Cast<byte,long>(result);
            var prefix = new float[width].AsSpan();
            int k = (int)op.First;
            for (int row = 0; row < values.Length / width; ++row)
            {
                token.ThrowIfCancellationRequested();
                float sum = 0;
                for (int col = 0; col < width; ++col) prefix[col] = sum += values[row * width + col];
                TensorPrimitives.Divide(prefix,sum,prefix);
                prefix[^1] = 1;
                for (int n = row*k; n < (row+1)*k; ++n)
                {
                    double u = Uniform(words,n);
                    int left = 0, right = width-1;
                    while (left < right)
                    {
                        int mid = (left+right)/2;
                        if (prefix[mid] < u) left = mid+1;
                        else right = mid;
                    }
                    indices[n] = left;
                }
            }
            return;
        }
        var draws = MemoryMarshal.Cast<byte,double>(raw);
        bool dirichlet = op.Law == SampleLaw.Dirichlet;
        double[]? rowValues = dirichlet ? new double[width] : null;
        for (int row = 0; row < values.Length; row += width)
        {
            token.ThrowIfCancellationRequested();
            for (int j = 0; j < width; ++j)
            {
                int index = row+j;
                double gamma = Gamma(values[index],dirichlet,draws.Slice(index*3,3));
                if (rowValues != null) rowValues[j] = Math.Max(2.2250738585072014e-308,gamma);
                else output[index] = Math.Max(NormalFloor,(float)gamma);
            }
            if (rowValues == null) continue;
            double sum = TensorPrimitives.Sum<double>(rowValues);
            TensorPrimitives.Divide<double>(rowValues,sum,rowValues);
            for (int j = 0; j < width; ++j)
                output[row+j] = Math.Clamp((float)rowValues[j],NormalFloor,MathF.BitDecrement(1f));
        }
    }

    private static InvalidDataException Invalid() => new("Invalid distribution values or exhausted bounded random stream.");
}
