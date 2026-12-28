using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Exercise the exact FX overload and its stream transform separately. Synthetic
/// words let the regular contract tests reproduce every sample without starting PyTorch.</summary>
internal static partial class SampleOracle
{
    internal const int AdaptiveCalls = 10;
    internal const int Calls = 60;
    internal const int SequenceCalls = 7;
    internal const int DistributionCalls = 24;
    internal const int InitializerCalls = 4;
    internal const int PrivateWrites = 4 + 6 + 1 + InitializerCalls;
    internal const int Outputs = 28 + 9 + 3 + AdaptiveCalls / 2;
    private const int Length = 32;

    private sealed record Case(FxRegion Graph, FxTensor[] Inputs, LibrarySchema Pure);

    private static bool Sequence(LibrarySchema schema) => schema.Name is "randperm" or "log_normal" or "log_normal_";

    private static bool Extended(LibrarySchema schema) => schema.Name is "bernoulli" or "bernoulli_" or
        "exponential" or "exponential_" or "geometric" or "geometric_" or "cauchy" or "cauchy_" ||
        schema.Name == "randint_like" && schema.Overload.StartsWith("Tensor", StringComparison.Ordinal) ||
        schema is { Name: "random" or "random_", Overload: "" or "out" };

    private static Case Sample(LibrarySchema schema, bool native = false)
    {
        bool output = schema.Inputs.LastOrDefault()?.Out == true;
        var pure = schema.WritesState ? AtenOperations.FunctionalEquivalent(schema)! : schema;
        var args = new List<AtenArgument>();
        var shape = new AtenIntegers("size", pure.Name == "randperm" ? [Length] : [2, 16]);
        foreach (var attribute in schema.Attributes)
        {
            AtenArgument? value = attribute.Name switch
            {
                "num_samples" => new AtenInteger("num_samples", 16),
                "replacement" => new AtenFlag("replacement", true),
                "n" => new AtenInteger("n", Length),
                "names" or "generator" => new AtenNone(attribute.Name),
                "a" => new AtenNumber("a", -1),
                "b" => new AtenNumber("b", 3),
                "val" => new AtenNumber("val", -1.375),
                "size" => shape,
                "high" => new AtenInteger("high", pure.Overload.StartsWith("low", StringComparison.Ordinal) ? 5 : 8),
                "low" => new AtenInteger("low", -3),
                "from" => new AtenInteger("from", pure.Name == "uniform" ? -1 : -3),
                "to" => new AtenInteger("to", pure.Name == "uniform" ? 3 : pure.Overload == "from" ? 5 : 8),
                "mean" => new AtenNumber("mean", .25),
                "std" => new AtenNumber("std", .75),
                "median" => new AtenNumber("median", .5),
                "sigma" => new AtenNumber("sigma", 2),
                "p" when !attribute.HasDefault => new AtenNumber("p", .25),
                "lambd" => new AtenNumber("lambd", .5),
                _ => null
            };
            if (value != null) args.Add(value);
        }
        var inputs = pure.Inputs.Select(port =>
        {
            if (port.Name == "high") return new FxTensor(FxElementType.Int64, [], BitConverter.GetBytes(8L));
            var vector = new float[Length];
            for (int i = 0; i < vector.Length; i++)
                vector[i] = AtenOperations.IsAdaptiveDraw(schema.Name) ? schema.Name switch
                {
                    "binomial" when port.Name == "prob" => native ? (i%9)/8f : .25f,
                    "binomial" => native ? i%9 : 1,
                    "multinomial" => native ? i%6 : 1,
                    "poisson" => native ? (i%9)*.5f : 1,
                    _ => native ? .125f + (i%12)*.5f : 1
                } : port.Name switch
                {
                    "std" => (i % 5) * .25f, "mean" => i * .125f - 2,
                    "p" => (i % 13) / 12f,
                    "self" when pure is { Name: "bernoulli", Overload: "" } => (i % 13) / 12f,
                    "self" when AtenOperations.IsInitializer(schema) => i + 1,
                    _ => 0
                };
            return new FxTensor(FxElementType.Float32, [2, 16], MemoryMarshal.AsBytes(vector.AsSpan()).ToArray());
        }).ToArray();
        int n = inputs.Length;
        var slots = Enumerable.Range(0, n).ToList();
        var steps = new List<FxStep>();
        if (schema.WritesState)
        {
            if (n == 0)
                steps.Add(new(FxOp.Aten, -1, Call: new("zeros", "", [], new(shape, new AtenType("dtype",
                    pure.Name is "randint" or "randperm" ? ScalarType.Int64 : ScalarType.Float32)))));
            else if (pure.Name == "multinomial")
                steps.Add(new(FxOp.Aten, 0, Call: new("new_zeros", "", [0], new(shape, new AtenType("dtype",ScalarType.Int64)))));
            else
                steps.Add(new(FxOp.Aten, 0, Call: new("clone", "", [0], new())));
            if (output) slots.Add(n);
            else slots[0] = n;
        }
        steps.Add(new(FxOp.Aten, slots.FirstOrDefault(-1),
            Call: new(schema.Name, schema.Overload, [.. slots], new([.. args]))));
        if (schema.WritesState)
        {
            int value = n + steps.Count - 1;
            steps.Add(new(FxOp.Aten, value, Call: new("clone", "", [value], new())));
        }
        return new(new(0, n, steps, [n + steps.Count - 1]), inputs, pure);
    }

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var test = Sample(schema);
        if (AtenOperations.IsInitializer(schema) && !AtenOperations.IsSample(schema))
        {
            var actual = new FxRegionExecutor(runtime, default, 1 << 20)
                .Execute(test.Graph, test.Inputs, default).Single();
            float value = test.Pure.Name == "zero" ? 0f : -1.375f;
            if (actual.Type != FxElementType.Float32 || !actual.Shape.SequenceEqual([2, 16]) ||
                MemoryMarshal.Cast<byte, float>(actual.Data).ContainsAnyExcept(value))
                throw new InvalidDataException("A private initializer did not fill its complete allocation.");
            return;
        }
        var request = FxSampling.Reserve(test.Graph, test.Inputs, default);
        if (AtenOperations.IsAdaptiveDraw(schema.Name))
        {
            var law = AtenOperations.AdaptiveLaw(schema.Name);
            var reservation = request.Inputs[^1];
            int size = law == SampleLaw.Multinomial ? Length : DrawReservation.Words(law,Length);
            if (reservation.Type != FxElementType.Int64 || reservation.Data.Length != size*sizeof(long))
                throw new InvalidDataException("Adaptive draw budget differs from reservation.");
            var raw = MemoryMarshal.Cast<byte,long>(reservation.Data);
            if (law == SampleLaw.Multinomial)
            {
                for (int i = 0; i < Length; ++i) raw[i] = (2L*(i%16)+1) << 48;
            }
            else if (law is SampleLaw.StandardGamma or SampleLaw.Dirichlet)
                for (int i = 2; i < raw.Length; i += 3) raw[i] = BitConverter.DoubleToInt64Bits(.5);
            var transform = new FxRegionExecutor(runtime,default,1<<20)
                .Execute(request.Region,request.Inputs,default).Single();
            if (!transform.Shape.SequenceEqual([2,16]) ||
                transform.Type != (law == SampleLaw.Multinomial ? FxElementType.Int64 : FxElementType.Float32))
                throw new InvalidDataException("Adaptive draw layout changed.");
            for (int i = 0; i < Length; ++i)
                if (law == SampleLaw.Multinomial ? MemoryMarshal.Cast<byte,long>(transform.Data)[i] != i%16 :
                    MemoryMarshal.Cast<byte,float>(transform.Data)[i] !=
                        (law == SampleLaw.StandardGamma ? 1f-1f/3f : law == SampleLaw.Dirichlet ? 1f/16f : 0f))
                    throw new InvalidDataException("Unexpected adaptive draw.");
            return;
        }
        if (Sequence(schema))
        {
            bool permutation = test.Pure.Name == "randperm";
            var packed = request.Inputs[^1].Data;
            if (permutation)
                for (int size = 2; size <= SampleTransform.MaximumPermutation; ++size)
                {
                    int high = FxSampling.PermutationBlock(size, out int width);
                    if (width < 1 || width >= size || high < 2 || high >= 1 << 28 ||
                        Enumerable.Range(0,width).Any(j => high % (size-j) != 0))
                        throw new InvalidDataException("A permutation group would change the CPU stream.");
                }
            if (packed.Length != Length * (permutation ? sizeof(int) : sizeof(double)))
                throw new InvalidDataException("Unexpected random transfer size.");
            for (int i = 0; i < Length; ++i)
                if (permutation) MemoryMarshal.Cast<byte,int>(packed)[i] = Length-i-1;
                else MemoryMarshal.Cast<byte,double>(packed)[i] = (i-15) / 8d;
            var y = new FxRegionExecutor(runtime,default,1<<20)
                .Execute(request.Region,request.Inputs,default).Single();
            if (permutation ? y.Type != FxElementType.Int64 || !y.Shape.SequenceEqual([Length]) :
                y.Type != FxElementType.Float32 || !y.Shape.SequenceEqual([2,16])) throw new InvalidDataException();
            for (int i = 0; i < Length; ++i)
                if (permutation ? MemoryMarshal.Cast<byte,long>(y.Data)[i] != (i == 0 ? Length-1 : i-1) :
                    MemoryMarshal.Cast<byte,float>(y.Data)[i] != (float)Math.Exp(.25 + .75 * (i-15) / 8d))
                    throw new InvalidDataException("A deterministic sequence transform changed a value.");
            return;
        }
        if (Extended(schema))
        {
            var samples = request.Inputs[^1];
            bool wide = AtenOperations.UsesWideSamples(schema);
            if (samples.Type != (wide ? FxElementType.Int64 : FxElementType.Int32))
                throw new InvalidDataException("A distribution reserved the wrong number of random bits.");
            for (int i = 0; i < Length; ++i)
            {
                if (wide) MemoryMarshal.Cast<byte,long>(samples.Data)[i] = (2L * i + 1) << 47;
                else MemoryMarshal.Cast<byte,int>(samples.Data)[i] = ((2 * i + 1) << 18) + i;
            }
            var values = new FxRegionExecutor(runtime, default, 1 << 20)
                .Execute(request.Region, request.Inputs, default).Single();
            if (!values.Shape.SequenceEqual([2,16]) || values.Type != FxElementType.Float32)
                throw new InvalidDataException("Unexpected distribution result.");
            for (int i = 0; i < Length; ++i)
            {
                double u = (2 * i + 1) / 64d;
                double p = test.Pure.Overload == "p" ? (schema.WritesState ? .5 : .25) : (i % 13) / 12f;
                float expected = test.Pure.Name switch
                {
                    "bernoulli" => u < p ? 1f : 0f,
                    "cauchy" => (float)(.5 - 2 * Math.Tan(Math.PI * (.5 - u))),
                    "exponential" => (float)(-2 * Math.Log(1d - u)),
                    "geometric" => (float)Math.Ceiling(Math.Log(u, .75)),
                    "random" => ((2 * i + 1) << 18) + i,
                    "randint_like" => i % 8,
                    _ => throw new InvalidDataException("Missing distribution fixture.")
                };
                if (expected != MemoryMarshal.Cast<byte,float>(values.Data)[i])
                    throw new InvalidDataException("Distribution disagrees with the independent reference.");
            }
            return;
        }
        var words = MemoryMarshal.Cast<byte, int>(request.Inputs[^1].Data);
        for (int i = 0; i < words.Length; i++)
            words[i] = ((i + 11) * 579297) & (SampleTransform.Resolution - 1);
        var result = new FxRegionExecutor(runtime, default, 1 << 20)
            .Execute(request.Region, request.Inputs, default).Single();
        var identity = test.Pure;
        if (!result.Shape.SequenceEqual([2, 16])) throw new InvalidDataException("Draw shape mismatch.");
        bool integer = identity.Name is "randint" or "randint_like" or "random";
        bool longs = identity.Name == "randint";
        if (result.Type != (longs ? FxElementType.Int64 : FxElementType.Float32))
            throw new InvalidDataException("Draw type mismatch.");
        for (int i = 0; i < Length; i++)
        {
            double expected;
            if (integer)
                expected = words[i] % 8 - (identity.Overload.StartsWith("low", StringComparison.Ordinal) ||
                    identity.Overload == "from" ? 3 : 0);
            else if (identity.Name is "rand" or "rand_like" or "uniform")
                expected = identity.Name == "uniform" ? words[i] / 4194304d - 1 : words[i] / 16777216d;
            else
            {
                int a = i & ~8;
                double r = Math.Sqrt(-2d * Math.Log(1d - words[a] / 16777216d));
                double angle = words[a + 8] * Math.Tau / 16777216d;
                double z = r * ((i & 8) == 0 ? Math.Cos(angle) : Math.Sin(angle));
                bool standard = identity.Name is "randn" or "randn_like";
                double mean = standard ? 0 : identity.Overload.StartsWith("Tensor_", StringComparison.Ordinal) ? i * .125 - 2 : .25;
                double std = standard ? 1 : identity.Overload.EndsWith("_Tensor", StringComparison.Ordinal) ? (i % 5) * .25 : .75;
                expected = z * std + mean;
            }
            double actual = longs ? MemoryMarshal.Cast<byte, long>(result.Data)[i] :
                MemoryMarshal.Cast<byte, float>(result.Data)[i];
            if (!double.IsFinite(actual) || Math.Abs(actual - expected) > (integer ? 0 : 1e-5))
                throw new InvalidDataException($"Sample {i}: expected {expected:G9} but received {actual:G9}.");
        }
    }
}
