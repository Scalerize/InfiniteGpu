using System.Globalization;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class FactoryOracle
{
    private static Example WindowSource(LibrarySchema schema)
    {
        const int length = 11;
        bool periodic = schema.Overload.Length == 0;
        var args = new List<AtenArgument> { new AtenInteger("window_length", length) };
        if (!periodic) args.Add(new AtenFlag("periodic", false));
        double alpha = .54, beta = schema.Name == "kaiser_window" ? 12 : .46;
        if (schema.Overload is "periodic_alpha" or "periodic_alpha_beta")
            args.Add(new AtenNumber("alpha", alpha = .625));
        if (schema.Overload is "periodic_alpha_beta" or "beta")
            args.Add(new AtenNumber("beta", beta = schema.Name == "kaiser_window" ? 4.5 : .25));

        float[] values = new float[length];
        for (int i = 0; i < values.Length; i++)
        {
            double t = (double)i / (periodic ? length : length - 1);
            double angle = 2 * Math.PI * t;
            values[i] = (float)(schema.Name switch
            {
                "hann_window" => .5 - .5 * Math.Cos(angle),
                "hamming_window" => alpha - beta * Math.Cos(angle),
                "blackman_window" => .42 - .5 * Math.Cos(angle) + .08 * Math.Cos(2 * angle),
                "bartlett_window" => 1 - Math.Abs(2 * t - 1),
                "kaiser_window" => Integral(2 * beta * Math.Sqrt(t * (1 - t))) / Integral(beta),
                _ => throw new InvalidDataException("Unknown window family.")
            });
        }
        return new([], new([.. args]), Float([length], values));

        // Independent quadrature for the ratio of modified Bessel functions.
        static double Integral(double x)
        {
            double result = 0;
            for (int i = 0; i < 128; i++) result += Math.Exp(x * Math.Cos((i + .5) * Math.PI / 128));
            return result;
        }
    }

    internal static (AtenArguments Arguments, FxTensor Expected) AllocationSource(LibrarySchema schema)
    {
        var source = Source(schema);
        return (source.Arguments, source.Expected);
    }

    private static Example Source(LibrarySchema schema)
    {
        if (schema.Name.EndsWith("_window", StringComparison.Ordinal)) return WindowSource(schema);
        var shape = new AtenIntegers("size", [2, 3]);
        Example example = (schema.Name, schema.Overload) switch
        {
            ("fft_fftfreq", "") => new([], new(new AtenInteger("n", 4), new AtenNumber("d", .5)),
                Float([4], [0, .5f, -1, -.5f])),
            ("fft_rfftfreq", "") => new([], new(new AtenInteger("n", 4), new AtenNumber("d", .5)),
                Float([3], [0, .5f, 1])),
            ("_list_to_tensor", "") => new([], new(new AtenIntegers("self", [5, -12, 9])),
                Int32([3], [5, -12, 9])),
            ("tensor", "") or ("as_tensor", "list") =>
                new([], new(new AtenIntegers("data", [5, -12, 9])),
                    Long([3], [5, -12, 9])),
            ("arange", "") => new([], new(new AtenInteger("end", 4)), Long([4], [0, 1, 2, 3])),
            ("arange", "start") => new([], new(new AtenInteger("start", -2), new AtenInteger("end", 2)),
                Long([4], [-2, -1, 0, 1])),
            ("arange", "start_step") => new([], new(new AtenNumber("start", 1.25), new AtenNumber("end", -.125),
                new AtenNumber("step", -.5)), Float([3], [1.25f, .75f, .25f])),
            ("range", "") => new([], new(new AtenInteger("start", -1), new AtenInteger("end", 1)),
                Float([3], [-1, 0, 1])),
            ("range", "step") => new([], new(new AtenInteger("start", 9), new AtenInteger("end", 2),
                new AtenInteger("step", -3), new AtenType("dtype", ScalarType.Int64)), Long([3], [9, 6, 3])),
            ("full", _) => new Example([], new(shape, new AtenInteger("fill_value", -9)),
                Long([2, 3], [-9, -9, -9, -9, -9, -9])),
            ("ones", _) => new([], new(shape), Float([2, 3], [1, 1, 1, 1, 1, 1])),
            ("zeros", _) => new([], new(shape, new AtenType("dtype", ScalarType.Bool)),
                new(FxElementType.Bool, [2, 3], new byte[6])),
            ("scalar_tensor", _) => new([], new(new AtenInteger("s", -7)), Float([], [-7])),
            ("tensor" or "as_tensor", "float") => new([], new(new AtenNumber("t", .125)), Float([], [.125f])),
            ("tensor" or "as_tensor", "int") => new([], new(new AtenInteger("t", 173)), Long([], [173])),
            ("tensor" or "as_tensor", "bool") => new([], new(new AtenFlag("t", true)),
                new(FxElementType.Bool, [], [1])),
            ("eye", "") => new([], new(new AtenInteger("n", 2)), Float([2, 2], [1, 0, 0, 1])),
            ("eye", "m") => new([], new(new AtenInteger("n", 2), new AtenInteger("m", 3),
                new AtenType("dtype", ScalarType.Int64)), Long([2, 3], [1, 0, 0, 0, 1, 0])),
            _ => throw new InvalidDataException("Unknown source signature.")
        };
        return schema.Overload == "names"
            ? example with { Arguments = new([.. example.Arguments.Values, new AtenNone("names")]) } : example;
    }

    internal static void RejectInvalidSources()
    {
        var shape = new AtenIntegers("size", [2, 3]);
        var create = new FxAtenCall("ones", "", [], new(shape));
        var input = Float([], [1]);
        var step = new FxStep(FxOp.Aten, -1, Call: create);
        var plan = new FxRegion(2, 0, [step], [0]);
        Reject(plan with { Steps = [step with { Input = 0 }] });
        Reject(plan with { Steps = [step with { Input = -2 }] });
        Reject(plan with { Steps = [step with { Call = new("neg", "", [], new()) }] });
        Reject(plan with { Steps = [step with { Call = new("add_", "Tensor", [], new()) }] });
        Reject(plan with { Steps = [step with { Call = create with { Output = 1 } }] });
        Reject(plan with { Steps = [new(FxOp.Neg, -1)] });
        Reject(plan with { InputCount = 1, Outputs = [1], Steps = [new(FxOp.Aten, 0,
            Call: create with { Slots = [0] })] }, input);
        Reject(Call("ones", new AtenIntegers("size", [int.MaxValue, 2])));
        Reject(Call("zeros", new AtenIntegers("size", [2, 0])));
        Reject(Call("zeros", shape, new AtenType("dtype", ScalarType.Float64)));
        Reject(Call("ones", shape, new AtenFlag("pin_memory", true)));
        Reject(Call("eye", new AtenInteger("n", -1)));
        Reject(Call("full", shape));
        Reject(Call("tensor", new AtenInteger("t", 4), new AtenFlag("requires_grad", true)));
        Reject(Call("ones", new AtenIntegers("size", [1024, 1024])));

        FxRegion Call(string name, params AtenArgument[] args) => plan with
        {
            Steps = [step with { Call = new(name, name == "tensor" ? "int" : "", [], new(args)) }]
        };

        static void Reject(FxRegion region, params FxTensor[] inputs)
        {
            try { FxBinding.ForExecution(region, inputs, 4096, false, default); }
            catch (Exception error) when (error is InvalidDataException or NotSupportedException) { return; }
            throw new InvalidDataException("A malformed factory call was accepted.");
        }
    }

    private static void CheckHighLevel(nint torch, AtenDispatcher dispatcher, FxPipeExecutor executor,
        ref int calls, ref int elements)
    {
        using var f = new Frame();
        var codec = new Tensors(f, torch);
        foreach (bool asText in new[] { false, true })
        {
            var entry = f.Attr(torch, "ones");
            var arguments = f.Tuple([f.Integer(2), f.Integer(3)]);
            var keywords = f.Own(Api.PyDict_New());
            var cpu = f.String("cpu");
            var device = asText ? cpu : f.Call(f.Attr(torch, "device"), cpu);
            if (Api.PyDict_SetItemString(keywords, "device", device) != 0 ||
                Api.PyDict_SetItemString(keywords, "layout", f.Attr(torch, "strided")) != 0) throw Frame.Failed();
            var native = f.Own(Api.PyObject_Call(entry, arguments, keywords));
            int bytes = 4096;
            var expected = codec.Read(f.Invoke(native, "contiguous"), ref bytes);
            var step = dispatcher.Read(f, "call_function", entry, arguments, keywords, []);
            var actual = executor.Execute(Build(calls++, 0, step), [], default).Single();
            Compare("torch.ones", expected, actual);
            elements += 6;
        }
    }

    private static void RunSources(nint torch, nint aten, AtenDispatcher dispatcher, FxPipeExecutor executor,
        ref int calls, ref int elements)
    {
        foreach (var signature in AtenOperations.Signatures.OrderBy(p => p.Name, StringComparer.Ordinal)
            .ThenBy(p => p.Overload, StringComparer.Ordinal))
        {
            var schema = AtenOperations.Resolve(signature.Name, signature.Overload)!;
            if (schema.Inputs.Length != 0 || schema.Name == AtenOperations.LayerState ||
                ArithmeticOracle.IsFactory(schema) || MatrixOracle.ComplexSource(schema)) continue;
            // dequantize.any carries tensors through an Any argument. MatrixOracle
            // exercises its list input and output via AnyDequantizeFixture.
            if (AtenOperations.IsAnyDequantize(schema)) continue;
            // These sources require their own allocation, storage or generator fixtures.
            if (AtenOperations.IsQuantizedAllocation(schema) || AtenOperations.IsDenseAllocation(schema) ||
                AtenOperations.IsEmptyCoo(schema) || schema.Name == "_make_dep_token" ||
                AtenOperations.IsSample(schema)) continue;
            Console.Error.WriteLine($"Checking {signature.Name}.{signature.Overload}.");
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var builtins = f.Import("builtins");
            // The generic t[] overloads are JIT schemas. Eager PyTorch exposes them on torch itself.
            bool literal = (signature.Name, signature.Overload) is ("tensor", "") or ("as_tensor", "list");
            var function = literal ? f.Attr(torch, signature.Name) : f.Attr(f.Attr(aten, signature.Name),
                signature.Overload.Length == 0 ? "default" : signature.Overload);
            nint data = 0;
            var kwargs = f.Own(Api.PyDict_New());
            var example = Source(schema);
            foreach (var arg in example.Arguments.Values)
            {
                var value = arg switch
                {
                    AtenInteger scalar => f.Integer(checked((int)scalar.Value)),
                    AtenFlag flag => f.Boolean(flag.Value),
                    AtenNone => f.Attr(builtins, "None"),
                    AtenType type => f.Attr(torch, type.Value switch
                    {
                        ScalarType.Bool => "bool", ScalarType.Int64 => "int64", _ => "float32"
                    }),
                    AtenNumber scalar => f.Call(f.Attr(builtins, "float"),
                        f.String(scalar.Value.ToString(CultureInfo.InvariantCulture))),
                    AtenIntegers list => f.Call(f.Attr(builtins, "list"),
                        f.Tuple(Array.ConvertAll(list.Values, item => f.Integer(checked((int)item))))),
                    _ => throw new InvalidDataException()
                };
                if (literal && arg.Name == "data") data = value;
                else if (Api.PyDict_SetItemString(kwargs, arg.Name, value) != 0) throw Frame.Failed();
            }

            var args = f.Tuple(data == 0 ? [] : [data]);
            var native = f.Own(Api.PyObject_Call(function, args, kwargs));
            int budget = 4096;
            var expected = codec.Read(f.Invoke(native, "contiguous"), ref budget);
            Compare(signature.Name, example.Expected, expected);
            var step = dispatcher.Read(f, "call_function", function, args, kwargs, []);
            if (step.Call?.Name != signature.Name || step.Call.Overload != signature.Overload)
                throw new InvalidDataException("Source overload was lost.");
            var actual = executor.Execute(Build(calls++, 0, step), [], default).Single();
            Compare(signature.Name, expected, actual);
            elements += actual.Shape.Aggregate(1, (n, extent) => n * extent);
        }
    }
}
