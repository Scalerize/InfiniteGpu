using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

public static partial class AtenOperations
{
    public const string FusedDropout = "_fused_dropout";

    public static float Retention(AtenArguments args)
    {
        if (args.Get("generator") is not (null or AtenNone) ||
            args.Get("p") is not AtenNumber { Value: > 0 and <= 1 } keep ||
            !float.IsFinite(1f / (float)keep.Value)) throw Invalid();
        return (float)keep.Value;
    }

    private static AtenBinding BindFusedDropout(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int output)
    {
        args.Validate(schema);
        if (inputs is not [{ Type: ScalarType.Float32, VariableAxis: null } source,
            { Type: ScalarType.UInt8, IsAffineQuantized: false, VariableAxis: null } mask] ||
            !source.Dimensions.SequenceEqual(mask.Dimensions) || output is not (0 or 1)) throw Invalid();
        // Unlike native_dropout this overload takes a retention probability.
        float keep = Retention(args);
        return output == 0
            ? new(new TensorSeries(OperationKind.MaskScale, scale: 1f / keep, variant: true), [0, 1], [], source)
            : new(new MatrixResultCopy(), [1], [], mask);
    }

    public static bool IsSample(LibrarySchema schema) =>
        Operations.TryGetValue((schema.Name, schema.Overload), out var kind) && kind == OperationKind.RandomSample;

    // These kernels produce a new value from the old state. No pure ATen twin
    // exists. Require the precise pinned signature, including the alias on
    // the first operand and the returned value. The FX owner proves isolation.
    public static OperationKind? PrivateUpdateKind(LibrarySchema schema)
    {
        if (schema is not { Dialect: "aten", Domain: "aten", Overload: "", Since: null,
                Mutable: true, WritesState: true, Deprecated: false,
                Inputs: [{ Name: "self", Position: 0 }, ..], Outputs: [var result] } ||
            !Destination(schema.Inputs[0]) || !Destination(result) ||
            !ReferenceEquals(schema, Resolve(schema.Name, "")) ||
            !Operations.TryGetValue((schema.Name, ""), out var kind)) return null;
        return (kind, schema.Name, schema.Inputs.Length, schema.Attributes.Length) switch
        {
            (OperationKind.CounterRandom, "_fill_mem_eff_dropout_mask_", 1, 3) or
            (OperationKind.SobolSequence, "_sobol_engine_initialize_state_", 1, 1) or
            (OperationKind.SobolSequence, "_sobol_engine_scramble_", 2, 1) or
            (OperationKind.SobolSequence, "_sobol_engine_ff_", 2, 3) => kind,
            _ => null
        };
    }

    public static AtenBinding BindPrivateUpdate(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int output) => (PrivateUpdateKind(schema), output) switch
        {
            (OperationKind.CounterRandom, 0) => BindAttentionUniforms(schema, inputs, args),
            (OperationKind.SobolSequence, 0) => BindDigitalSequence(schema, inputs, args, 0),
            _ => throw Invalid()
        };

    public static AtenBinding BindDigitalSequence(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args, int output)
    {
        if (Kind(schema) != OperationKind.SobolSequence || inputs.Count != schema.Inputs.Length ||
            (uint)output >= schema.Outputs.Length) throw Invalid();
        args.Validate(schema);
        SobolStep step = schema.Name switch
        {
            "_sobol_engine_initialize_state_" => SobolStep.Initialize,
            "_sobol_engine_scramble_" => SobolStep.Scramble,
            "_sobol_engine_ff_" => SobolStep.Advance,
            "_sobol_engine_draw" when args.Get("dtype") is null or AtenNone or AtenType { Value: ScalarType.Float32 } =>
                output == 0 ? SobolStep.Points : SobolStep.Advance,
            _ => throw Unsupported()
        };
        bool movement = step is SobolStep.Points or SobolStep.Advance;
        var op = new SobolSequence(step,checked((int)args.Integer("dimension")),
            movement ? checked((int)args.Integer("n")) : 0,
            movement ? checked((int)args.Integer("num_generated")) : 0);
        return new(op,[.. Enumerable.Range(0,inputs.Count)],[],RegionShapes.Infer(op,[..inputs]));
    }

    // The CUDA debugging operator writes the uniforms themselves. The caller applies the threshold.
    public static AtenBinding BindAttentionUniforms(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs,
        AtenArguments args)
    {
        if (Kind(schema) != OperationKind.CounterRandom ||
            inputs is not [{ Type: ScalarType.Float32, Dimensions: [_, _, > 0 and <= 1024, _] }]) throw Invalid();
        args.Validate(schema);
        double p = args.Number("dropout_p", double.NaN);
        if (!double.IsFinite(p) || p < 0 || p > 1) throw Invalid();
        var counter = new CounterRandom(args.Integer("seed"), args.Integer("offset"));
        return new(counter, [0], [], RegionShapes.Infer(counter, [inputs[0]]));
    }

    public static SampleLaw AdaptiveLaw(string name) => name switch
    {
        "_standard_gamma" => SampleLaw.StandardGamma,
        "_sample_dirichlet" => SampleLaw.Dirichlet,
        "poisson" => SampleLaw.Poisson,
        "binomial" => SampleLaw.Binomial,
        "multinomial" => SampleLaw.Multinomial,
        _ => throw Unsupported()
    };

    public static bool IsAdaptiveDraw(string name) =>
        name is "_standard_gamma" or "_sample_dirichlet" or "poisson" or "binomial" or "multinomial";

    public static bool UsesWideSamples(LibrarySchema schema) => schema.Name is
        "_standard_gamma" or "_sample_dirichlet" or "poisson" or "binomial" or "multinomial" or
        "log_normal" or "log_normal_" or
        "cauchy" or "cauchy_" or "exponential" or "exponential_" or "geometric" or "geometric_" ||
        schema is { Name: "bernoulli" or "bernoulli_", Overload: "p" or "float" or "float_out" };

    // Optional factory arguments omitted by an out overload describe the private
    // output allocation. All distribution arguments must retain their exact type.
    private static LibrarySchema? SampleEquivalent(LibrarySchema mutation)
    {
        if (mutation is not { WritesState: true, Mutable: true, Deprecated: false, Inputs.Length: > 0,
            Outputs: [{ Type: "Tensor", Alias: { Write: true, Before: ["a"], After: ["a"] } }] } ||
            !ReferenceEquals(mutation, Resolve(mutation.Name, mutation.Overload))) return null;
        bool output = mutation.Inputs[^1].Out;
        var target = output ? mutation.Inputs[^1] : mutation.Inputs[0];
        if (target is not { Type: "Tensor", Alias: { Write: true, Before: ["a"], After: ["a"] } } ||
            target.Name != (output ? "out" : "self")) return null;
        string name = mutation.Name is "normal_" || mutation is { Name: "normal", Overload: "out" }
            ? "normal_functional" : output ? mutation.Name : mutation.Name[..^1];
        bool defaultP = name == "bernoulli" && mutation.Overload is "float_out" or "float";
        string overload = defaultP ? "p" : output ? OutputBase(name, mutation.Overload) : mutation.Overload;
        var pure = Resolve(name, overload);
        if (pure is not { WritesState: false, Outputs: [{ Alias: null }] } || Kind(pure) != OperationKind.RandomSample)
            return null;
        if (defaultP)
            return pure.Inputs is [var self] && mutation.Inputs.Length == (output ? 2 : 1) &&
                self == mutation.Inputs[0] with { Alias = null } &&
                pure.Attributes is [{ Name: "p", Type: "float" } p, var gen] &&
                mutation.Attributes is [var optionalP, var optionalGen] && gen == optionalGen &&
                optionalP == p with { HasDefault = true, Required = false, Default = "0.5" } ? pure : null;
        if (!output)
            return pure.Inputs.Length == mutation.Inputs.Length && pure.Inputs.Length > 0 &&
                pure.Inputs[0] == target with { Alias = null } &&
                pure.Inputs.AsSpan()[1..].SequenceEqual(mutation.Inputs.AsSpan()[1..]) &&
                pure.Attributes.SequenceEqual(mutation.Attributes) ? pure : null;
        if (!mutation.Inputs.AsSpan()[..^1].SequenceEqual(pure.Inputs) ||
            target.Position != mutation.Inputs.Length + mutation.Attributes.Length - 1) return null;
        int n = 0, skipped = 0;
        foreach (var attribute in pure.Attributes)
        {
            if (attribute.Name is "dtype" or "device" or "layout" or "pin_memory")
            {
                if (attribute.Required || !attribute.KeywordOnly || !attribute.Nullable) return null;
                skipped++;
                continue;
            }
            if (n >= mutation.Attributes.Length ||
                attribute != mutation.Attributes[n] with { Position = mutation.Attributes[n].Position + skipped })
                return null;
            ++n;
        }
        return n == mutation.Attributes.Length ? pure : null;
    }

    private static AtenBinding DrawCall(LibrarySchema schema, IReadOnlyList<TensorSpec> inputs, AtenArguments args)
    {
        args.Validate(schema);
        if (inputs.Count != schema.Inputs.Length + 1 ||
            inputs[^1].Type != (UsesWideSamples(schema) ? ScalarType.Int64 : ScalarType.Int32) ||
            args.Get("names") is not (null or AtenNone) || args.Get("generator") is not (null or AtenNone) ||
            args.Get("device") is not (null or AtenNone) || args.Get("layout") is not (null or AtenNone) ||
            args.Get("memory_format") is not (null or AtenNone) || args.Flag("pin_memory")) throw Unsupported();
        bool shape = schema.Inputs.Length == 0;
        if (shape && (schema.Name == "randperm" ?
            inputs[^1].Dimensions is not [var extent] || extent != args.Integer("n") :
            !inputs[^1].Dimensions.AsSpan().SequenceEqual(args.Axes("size")))) throw Invalid();
        bool randint = schema.Name is "randint" or "randint_like" or "randperm";
        var type = (args.Get("dtype") as AtenType)?.Value ?? (shape
            ? randint ? ScalarType.Int64 : ScalarType.Float32 : inputs[0].Type);
        var source = shape ? SampleInputs.Fixed : SampleInputs.Like;
        SampleTransform operation;
        if (schema.Name == "multinomial")
        {
            if (!args.Flag("replacement") || args.Integer("num_samples") is < 2 or > 4096) throw Unsupported();
            operation = new(SampleLaw.Multinomial, source, ScalarType.Int64, args.Integer("num_samples"), 0);
        }
        else if (IsAdaptiveDraw(schema.Name))
        {
            var law = AdaptiveLaw(schema.Name);
            operation = new(law, law == SampleLaw.Binomial ? SampleInputs.Both : source, type, 0, 0);
        }
        else if (schema.Name == "randperm")
            operation = new(SampleLaw.Permutation, source, type, 0, 0);
        else if (schema.Name == "log_normal")
            operation = new(SampleLaw.LogNormal, source, type, Parameter("mean", 1), Parameter("std", 2));
        else if (schema.Name == "cauchy")
            operation = new(SampleLaw.Cauchy, source, type, Parameter("median", 0), Parameter("sigma", 1));
        else if (schema.Name == "geometric")
            operation = new(SampleLaw.Geometric, source, type, Parameter("p", 0), 0);
        else if (schema.Name == "exponential")
            operation = new(SampleLaw.Exponential, source, type, Parameter("lambd", 1), 0);
        else if (schema.Name == "bernoulli")
            operation = schema.Overload switch
            {
                "" => new(SampleLaw.Bernoulli, SampleInputs.Probabilities, type, 0, 0),
                "Tensor" => new(SampleLaw.Bernoulli, SampleInputs.LikeProbabilities, type, 0, 0),
                "p" => new(SampleLaw.Bernoulli, source, type, Parameter("p", .5f), 0),
                _ => throw Unsupported()
            };
        else if (schema.Name == "random" && schema.Overload == "")
            operation = new(SampleLaw.FloatInteger, source, type, 0, 0);
        else if (schema.Name == "randint_like" && schema.Inputs.Length == 2)
            operation = new(SampleLaw.TensorInteger, SampleInputs.LikeLimit, type, 0, 0);
        else if (randint || schema.Name == "random")
        {
            var low = args.Integer(randint ? "low" : "from");
            if (args.Get(randint ? "high" : "to") is not AtenInteger end ||
                low is < -SampleTransform.Resolution or > SampleTransform.Resolution ||
                end.Value is < -SampleTransform.Resolution or > SampleTransform.Resolution)
                throw Unsupported();
            operation = new(SampleLaw.Integer, source, type, low, end.Value);
        }
        else if (schema.Name is "uniform" or "rand" or "rand_like")
            operation = new(SampleLaw.Uniform, source, type, Parameter("from", 0), Parameter("to", 1));
        else
        {
            if (schema.Name == "normal")
                source = schema.Overload switch
                {
                    "Tensor_Tensor" => SampleInputs.Both,
                    "Tensor_float" => SampleInputs.Means,
                    "float_Tensor" => SampleInputs.Deviations,
                    "float_float" => SampleInputs.Fixed,
                    _ => throw Unsupported()
                };
            operation = new(SampleLaw.Gaussian, source, type, Parameter("mean", 0), Parameter("std", 1));
        }
        return new(operation, [.. Enumerable.Range(0, inputs.Count)], [], RegionShapes.Infer(operation, [.. inputs]));

        float Parameter(string key, float fallback)
        {
            double value = args.Number(key, fallback);
            if (!float.IsFinite((float)value) || value != (float)value) throw Unsupported();
            return (float)value;
        }
    }
}
