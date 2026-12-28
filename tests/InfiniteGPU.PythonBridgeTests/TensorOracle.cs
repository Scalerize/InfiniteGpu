using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal sealed record TensorCase(FxTensor[] Inputs, AtenArguments Arguments, float[] Expected, int[]? OutputShape = null,
    bool SignedZero = false, bool Functional = false)
{
    internal long[]? Integers { get; init; }
    internal byte[]? Flags { get; init; }
    internal OperationKind? ResolvedKind { get; init; }
    internal bool NormalizedFilter { get; init; }

    internal FxRegion Region(LibrarySchema schema)
    {
        int n = Inputs.Length;
        int[] slots = [.. Enumerable.Range(0, n)];
        if (schema.Name == "_triton_multi_head_attention") slots = [0, 0, 0, 1, 2, 3, 4];
        if (schema is { Name: "set_", Overload: "source_Tensor_storage_offset" })
            return new(0, n, [Clone(1), Clone(0), new(FxOp.Aten, n + 1,
                Call: new(schema.Name, schema.Overload, [n + 1, n], Arguments)), Clone(n + 2, true)], [n + 3]);
        if (schema.Inputs[^1].Out) slots = [.. slots, n];
        else if (schema.WritesState || schema.Name == "_lazy_clone") slots[0] = n;
        var call = new FxStep(FxOp.Aten, slots[0], Call: new(schema.Name, schema.Overload, slots, Arguments));
        return schema.WritesState || schema.Name == "_lazy_clone"
            ? new(0, n, [Clone(0), call, Clone(n + 1, AtenOperations.IsShapeWrite(schema))], [n + 2])
            : AtenOperations.MayAliasInput(schema) ? new(0, n, [call, Clone(n)], [n + 1])
            : new(0, n, [call], [n]);

        static FxStep Clone(int i, bool contiguous = false) => new(FxOp.Aten, i,
            Call: new("clone", "", [i], contiguous ? new(new AtenText("memory_format", "contiguous_format")) : new()));
    }
}

/// <summary>Validate typed results against both a direct PyTorch call and an independent fixture.
/// Stateful forms must consume an unobservable temporary, never the caller's own tensor.</summary>
internal static class TensorOracle
{
    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema, IEnumerable<TensorCase> cases)
    {
        var executor = new FxRegionExecutor(runtime, default, 4096);
        foreach (var sample in cases)
        {
            var region = sample.Region(schema);
            ValidateBinding(region, schema, sample);
            Verify(sample, executor.Execute(region, sample.Inputs, default).Single());
        }
    }

    private static void ValidateBinding(FxRegion region, LibrarySchema schema, TensorCase sample)
    {
        var binding = FxBinding.ForExecution(region, sample.Inputs, 4096, false, default);
        var kind = schema is { Name: "diag" } && sample.Inputs[0].Shape.Length == 1
            ? OperationKind.DiagonalEmbedding : AtenOperations.Kind(schema);
        var step = binding.Program.Steps.Single(s => ReferenceEquals(s.Contract?.Schema, schema));
        if (step.Operation.Kind != (sample.ResolvedKind ?? kind))
            throw new InvalidDataException("An operator lost its exact source contract.");
    }

    private static void Verify(TensorCase sample, FxTensor result)
    {
        if (sample.Flags is { } flags)
        {
            if (result.Type != FxElementType.Bool ||
                !result.Shape.SequenceEqual(sample.OutputShape ?? sample.Inputs[0].Shape) ||
                !result.Data.SequenceEqual(flags))
                throw new InvalidDataException("A boolean result differed from the independent reference.");
            return;
        }
        if (sample.Integers is { } integers)
        {
            if (result.Type != FxElementType.Int64 ||
                !result.Shape.SequenceEqual(sample.OutputShape ?? sample.Inputs[0].Shape) ||
                !MemoryMarshal.Cast<byte, long>(result.Data).SequenceEqual(integers))
                throw new InvalidDataException("A signed integer result differed from the independent reference.");
            return;
        }
        var actual = MemoryMarshal.Cast<byte, float>(result.Data);
        if (result.Type != FxElementType.Float32 || !result.Shape.SequenceEqual(sample.OutputShape ?? sample.Inputs[0].Shape) ||
            actual.Length != sample.Expected.Length)
            throw new InvalidDataException("An operator changed the tensor shape or type.");
        for (int i = 0; i < actual.Length; ++i)
        {
            float expected = sample.Expected[i];
            // Renormalization at image edges and the ordering of transposed reductions
            // can differ by a few FP32 rounding units. Other fixtures stay bit-exact.
            bool near = sample.NormalizedFilter && float.IsFinite(expected) &&
                Math.Abs(actual[i] - expected) <= 2e-6f * (1f + Math.Abs(expected));
            if (!near && !actual[i].Equals(expected) || sample.SignedZero && expected == 0 &&
                float.IsNegative(actual[i]) != float.IsNegative(expected))
                throw new InvalidDataException($"Reference mismatch at {i}, expected {expected:R}, got {actual[i]:R}.");
        }
    }

    internal static void Run(string runtime, string model, string name, int count, Func<LibrarySchema, bool> matches,
        Func<LibrarySchema, IEnumerable<TensorCase>> samples, bool gradients = false, bool varySeed = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        var compiler = new FxCompiler(scope, torch);
        if (gradients) scope.Invoke(torch, "set_grad_enabled", scope.Boolean(true));
        int calls = 0, values = 0;
        bool normalizedFilter = false;
        var signatures = AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(matches).OrderBy(s => s.Signature, StringComparer.Ordinal).ToArray();
        foreach (var schema in signatures)
        foreach (var sample in samples(schema))
        {
            normalizedFilter |= sample.NormalizedFilter;
            using var f = new Frame();
            Console.Error.WriteLine($"Checking {schema.Name}.{schema.Overload}, fixture {calls + 1}.");
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            bool interpolate = sample.Functional && schema.Name.Contains("upsample_", StringComparison.Ordinal);
            var target = sample.Functional && schema.Name is "cdist" or "bucketize" or "searchsorted" or
                "quantile" or "nanquantile" or "median" or "nanmedian"
                ? f.Attr(torch, schema.Name)
                : sample.Functional && schema.Name == SequencePaddingOracle.Name
                ? f.Attr(f.Import("torch.nn.utils.rnn"), schema.Name)
                : sample.Functional
                ? f.Attr(f.Attr(f.Attr(torch, "nn"), "functional"), schema.Name switch
                {
                    _ when interpolate => "interpolate",
                    "im2col" => "unfold", "col2im" => "fold", _ => schema.Name
                })
                : f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var nodes = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            var tensors = sample.Inputs.Select(codec.Write).ToArray();
            var differentiable = gradients
                ? tensors.Where((_, i) => sample.Inputs[i].Type == FxElementType.Float32 &&
                    (schema.Name != "soft_margin_loss" || i != 1)).ToArray()
                : [];
            foreach (var tensor in differentiable) f.Invoke(tensor, "requires_grad_", f.Boolean(true));
            var result = Invoke(nodes, true);
            f.Invoke(graph, "output", AtenOperations.MayAliasInput(schema)
                ? Copy(result, AtenOperations.IsShapeWrite(schema)) : result);
            var plan = compiler.Read(f, calls, module);
            if (!plan.TensorArguments.SequenceEqual(Enumerable.Range(0, sample.Inputs.Length)))
                throw new InvalidDataException("An operator changed its arguments.");
            ValidateBinding(plan.Region, schema, sample);
            int budget = 2048;
            var native = schema.Name == "max_pool2d_backward"
                ? PoolGradientOracle.RecomputedReference(f, aten, tensors, sample.Arguments)
                : SpatialVariantOracle.Composed(schema)
                ? SpatialVariantOracle.Reference(f, aten, tensors, schema, sample.Arguments)
                : Invoke(tensors, false);
            Verify(sample, codec.Read(f.Invoke(native, "contiguous"), ref budget));
            if (!codec.Read(tensors[0], ref budget).Data.SequenceEqual(sample.Inputs[0].Data))
                throw new InvalidDataException("An operator wrote to its caller's tensor.");
            var region = gradients ? FxGradients.Forward(plan.Region) : plan.Region;
            if (gradients)
                FxGradients.CheckBackwardBudget(plan.Region,
                    FxBinding.ForExecution(region, sample.Inputs, 4096, true, default));
            var output = executor.Execute(region, sample.Inputs, default).Single();
            Verify(sample, output);
            calls++;
            values += sample.Integers?.Length ?? sample.Flags?.Length ?? sample.Expected.Length;
            if (gradients)
            {
                // A constant cotangent cannot expose an inverse permutation with the wrong axis.
                var cotangent = varySeed ? codec.Write(new(FxElementType.Float32, output.Shape,
                    MemoryMarshal.AsBytes(Enumerable.Range(1, sample.Expected.Length)
                        .Select(i => i * .125f).ToArray().AsSpan()).ToArray())) :
                    f.Invoke(f.Invoke(torch, "ones_like", native), "mul", f.Integer(2));
                var gradientReference = native;
                if (schema.Name == "narrow_copy")
                {
                    // PyTorch 2.10 has no autograd kernel for narrow_copy. The actual forward above
                    // still uses narrow_copy. Check the equivalent differentiable copy independently.
                    Console.Error.WriteLine("narrow_copy forward verified. Autograd reference uses narrow + clone.");
                    var narrow = f.Attr(f.Attr(aten, "narrow"), "default");
                    gradientReference = f.Call(clone, Invoke(tensors, false, narrow));
                    Verify(sample, codec.Read(gradientReference, ref budget));
                }
                var references = f.Invoke(f.Attr(torch, "autograd"), "grad", gradientReference, f.Tuple(differentiable), cotangent);
                var reverse = FxGradients.Backward(plan.Region, [.. sample.Inputs, output],
                    [codec.Read(cotangent, ref budget)]);
                _ = FxBinding.ForExecution(reverse.Region, reverse.Inputs, 4096, true, default);
                var actual = executor.Execute(reverse.Region, reverse.Inputs, default);
                if (actual.Count != differentiable.Length || Frame.Count(references) != actual.Count)
                    throw new InvalidDataException("A derivative was dropped.");
                if (tensors.Length != differentiable.Length)
                {
                    var frozen = FxGradients.FrozenTargets(plan.Region,
                        i => differentiable.Contains(tensors[i]));
                    var packed = codec.Gradients(sample.Inputs, actual, frozen);
                    if (Frame.Count(packed) != tensors.Length || sample.Inputs.Where((item, i) =>
                            (item.Type != FxElementType.Float32 || frozen.Contains(i)) &&
                            f.Item(packed, i) != f.Attr(f.Import("builtins"), "None")).Any())
                        throw new InvalidDataException("A non-differentiable input did not receive None.");
                }
                for (int i = 0; i < actual.Count; ++i)
                {
                    var expected = codec.Read(f.Invoke(f.Item(references, i), "contiguous"), ref budget);
                    var data = MemoryMarshal.Cast<byte, float>(expected.Data).ToArray();
                    Verify(sample with { OutputShape = expected.Shape, Expected = data }, actual[i]);
                    values += data.Length;
                }
                ++calls;
            }

            nint Copy(nint value, bool contiguous = false)
            {
                if (!contiguous) return f.Invoke(graph, "call_function", clone, f.Tuple([value]));
                var options = f.Own(Api.PyDict_New());
                if (Api.PyDict_SetItemString(options, "memory_format", f.Attr(torch, "contiguous_format")) != 0)
                    throw Frame.Failed();
                return f.Invoke(graph, "call_function", clone, f.Tuple([value]), options);
            }

            nint Invoke(nint[] arguments, bool symbolic, nint referenceTarget = 0)
            {
                var kwargs = f.Own(Api.PyDict_New());
                nint leadingScalar = 0, query = 0;
                if (interpolate)
                    Keyword("mode", f.String(schema.Name switch
                    {
                        "upsample_linear1d" => "linear", "upsample_bilinear2d" => "bilinear",
                        "upsample_trilinear3d" => "trilinear",
                        "upsample_bicubic2d" or "_upsample_bicubic2d_aa" => "bicubic",
                        "_upsample_bilinear2d_aa" => "bilinear",
                        _ => schema.Name.Contains("exact", StringComparison.Ordinal) ? "nearest-exact" : "nearest"
                    }));
                if (interpolate && schema.Name.EndsWith("_aa", StringComparison.Ordinal))
                    Keyword("antialias", f.Boolean(true));
                if (sample.Functional && schema.Name == "threshold") Keyword("inplace", f.Boolean(false));
                bool listInput = schema.Inputs[0].List;
                bool embedding = sample.Functional && schema.Name == "embedding";
                if (embedding) Keyword("weight", arguments[0]);
                else if (!listInput)
                    for (int i = 1; i < arguments.Length; ++i)
                    {
                        var parameter = arguments[i];
                        if (schema is { Name: "set_", Overload: "source_Tensor_storage_offset" })
                            parameter = symbolic ? Copy(parameter) : f.Call(clone, parameter);
                        Keyword(schema.Inputs[i].Name, parameter);
                    }
                if (schema.Name is "_embedding_bag_backward" or "_embedding_bag_dense_backward")
                    Keyword("per_sample_weights", f.Attr(f.Import("builtins"), "None"));
                foreach (var argument in sample.Arguments.Values)
                    Keyword(interpolate ? argument.Name switch
                    {
                        "output_size" => "size", "scale_factors" => "scale_factor", _ => argument.Name
                    } : argument.Name, argument switch
                    {
                        AtenInteger { Name: "compute_mode" } code when sample.Functional && schema.Name == "cdist" =>
                            f.String(code.Value switch
                            {
                                0 => "use_mm_for_euclid_dist_if_necessary",
                                1 => "use_mm_for_euclid_dist",
                                2 => "donot_use_mm_for_euclid_dist",
                                _ => throw new InvalidDataException()
                            }),
                        AtenInteger { Name: "reduction" } mode when sample.Functional =>
                            f.String(mode.Value switch { 0 => "none", 1 => "mean", 2 => "sum", _ => throw new InvalidDataException() }),
                        AtenIntegers list => f.Tuple(list.Values.Select(v => f.Integer(checked((int)v))).ToArray()),
                        AtenInteger { Value: < int.MinValue or > int.MaxValue } integer =>
                            f.Invoke(f.Import("builtins"), "int", f.String(integer.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                        AtenInteger integer => f.Integer(checked((int)integer.Value)),
                        AtenText { Name: "device", Value: "cpu" } => f.Invoke(torch, "device", f.String("cpu")),
                        AtenText mode => f.String(mode.Value),
                        AtenNone => f.Attr(f.Import("builtins"), "None"),
                        AtenNumber number => f.Invoke(f.Import("builtins"), "float",
                            f.String(number.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))),
                        AtenType dtype when schema.Overload is "prim_Device" or "prim_dtype" =>
                            f.Integer(TorchTypeIndex.Encode(dtype.Value)),
                        AtenType { Value: ScalarType.Float32 } => f.Attr(torch, "float32"),
                        AtenFlag flag => f.Boolean(flag.Value),
                        _ => throw new InvalidDataException("Unexpected fixture attribute.")
                    });
                var first = listInput ? f.Tuple(arguments) : arguments[embedding ? 1 : 0];
                if (schema.Name == "_lazy_clone") first = symbolic ? Copy(first) : f.Call(clone, first);
                nint destination = 0;
                if (schema.WritesState)
                {
                    destination = symbolic ? Copy(first) : f.Call(clone, first);
                    if (schema.Inputs[^1].Out) Keyword(schema.Inputs[^1].Name, destination);
                    else first = destination;
                }
                if (leadingScalar != 0)
                {
                    Keyword(schema.Inputs[0].Name, first);
                    first = leadingScalar;
                }
                var positional = query == 0 ? f.Tuple([first]) : f.Tuple([first, query]);
                if (symbolic) return f.Invoke(graph, "call_function", target, positional, kwargs);
                if (ExplicitProductOracle.Includes(schema))
                {
                    // 2.10 registers the dtype variants on CUDA only. The FX graph above
                    // retains the exact overload. The CPU reference uses its same-type
                    // equivalent, including the independent destination for dtype_out.
                    if (f.Invoke(kwargs, "pop", f.String("out_dtype")) != f.Attr(torch, "float32") ||
                        sample.Inputs.Any(input => input.Type != FxElementType.Float32))
                        throw new InvalidDataException("A mixed product cannot use the FP32 reference.");
                    referenceTarget = f.Attr(f.Attr(aten, schema.Name), schema.WritesState ? "out" : "default");
                    Console.Error.WriteLine($"Equivalent FP32 CPU reference for {schema.Name}.{schema.Overload}.");
                }
                var value = f.Own(Api.PyObject_Call(referenceTarget == 0 ? target : referenceTarget, positional, kwargs));
                if (destination != 0)
                {
                    int remaining = 128;
                    if (AtenOperations.IsShapeWrite(schema))
                    {
                        if (value != destination)
                            throw new InvalidDataException("An in-place view lost its tensor identity.");
                        value = f.CallNamed(clone, value, ("memory_format", f.Attr(torch, "contiguous_format")));
                        Verify(sample, codec.Read(f.Invoke(destination, "contiguous"), ref remaining));
                    }
                    else Verify(sample, codec.Read(destination, ref remaining));
                }
                return value;

                void Keyword(string name, nint value)
                {
                    if (sample.Functional && schema.Name == "searchsorted" && name == "self")
                    {
                        query = value;
                        return;
                    }
                    if (schema.Inputs[0].Position == 1 && name is "self" or "element")
                    {
                        leadingScalar = value;
                        return;
                    }
                    if (Api.PyDict_SetItemString(kwargs, name, value) != 0) throw Frame.Failed();
                }
            }
        }
        if (calls != count) throw new InvalidDataException("Incomplete operator coverage.");
        string reference = gradients ? "native autograd and independent forward values" : "PyTorch and independent iteration";
        string tolerance = normalizedFilter ? "checked (2e-6 tolerance on normalized filter results)" : "exact";
        Console.Error.WriteLine($"PASS {signatures.Length} ATen {name} signatures, {calls} FX/IPC calls, " +
            $"{values} {tolerance} values vs {reference}.");
    }
}
