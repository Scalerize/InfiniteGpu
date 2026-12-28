using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

/// <summary>Exercise non-aliasing reduction outputs whose result shape differs from the input.
/// The erased allocation is independently validated on both sides of the pipe.</summary>
internal static class ReductionOutputOracle
{
    internal const int Count = 17;

    internal static void RejectSparseOnly()
    {
        foreach (string overload in new[] { "", "out", "ScalarOpt_dim_dtype", "ScalarOpt_dim_dtype_out" })
        {
            if (AtenOperations.Resolve("native_norm", overload) is not { } schema ||
                !AtenOperations.IsSparseConsumer(schema) || AtenOperations.Kind(schema) != OperationKind.LinearAlgebra)
                throw new InvalidDataException("A sparse-only norm disappeared or lost its layout constraint.");

            // Sparse inputs have to be supplied by an earlier sparse producer. Never reinterpret
            // an ordinary dense tensor as the values of an implicit sparse matrix.
            var dense = new TensorSpec(ScalarType.Float32, [2, 2]);
            try { AtenOperations.Bind(schema, [dense], new()); }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException) { continue; }
            throw new InvalidDataException("A sparse-only norm accepted a plain dense operand.");
        }
    }

    internal static bool Matches(LibrarySchema schema) =>
        schema.WritesState && !AtenOperations.IsMap(schema) && schema.Inputs[^1].Out &&
            AtenOperations.Kind(schema) is OperationKind.ReduceSum or
            OperationKind.ReduceMean or OperationKind.ReduceProd or OperationKind.ReduceL2 or OperationKind.ReduceLogSumExp;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var (input, allocation, attributes, expected) = Sample(schema);
        var source = new FxStep(FxOp.Aten, 0, Call: new("nansum", "", [0], allocation));
        var write = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload, [0, 1], attributes));
        var clone = new FxStep(FxOp.Aten, 2, Call: new("clone", "", [2], new()));
        var raw = new FxRegion(0, 1, [source, write, clone], [3]);
        var bound = FxBinding.ForExecution(raw, [input], 4096, false, default);
        if (bound.Program.Steps.Length != 2 || !ReferenceEquals(schema, bound.Program.Steps[0].Contract?.Schema) ||
            bound.Program.Steps[0].Operation is not Reduction)
            throw new InvalidDataException("A reduction output lost its original overload.");
        var result = new FxRegionExecutor(runtime, default, 4096).Execute(raw, [input], default).Single();
        Verify(result, expected);
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var dispatcher = scope.Attr(torch, "_C");
        foreach (string signature in new[] { "aten::native_norm", "aten::native_norm.ScalarOpt_dim_dtype" })
        {
            nint name = scope.String(signature);
            int HasKernel(string key) => Api.PyObject_IsTrue(scope.Invoke(dispatcher,
                "_dispatch_has_kernel_for_dispatch_key", name, scope.String(key)));
            if (HasKernel("CPU") != 0 || HasKernel("SparseCPU") != 1)
                throw new InvalidDataException("PyTorch changed sparse norm dispatch. Recheck dense support.");
        }
        Console.Error.WriteLine("PASS both native_norm operators require SparseCPU rather than dense CPU.");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(scope, torch);
        int calls = 0, values = 0;
        double error = 0;
        foreach (var schema in AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(Matches).OrderBy(s => s.Signature, StringComparer.Ordinal))
        {
            Console.Error.WriteLine($"Checking {schema.Name}.{schema.Overload}.");
            using var f = new Frame();
            var (input, allocation, attributes, expected) = Sample(schema);
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var x = f.Invoke(graph, "placeholder", f.String("x"));
            var source = codec.Write(input);
            var producer = f.Attr(f.Attr(aten, "nansum"), "default");
            var temporary = Invoke(x, producer, allocation, true);
            var storage = Invoke(source, producer, allocation, false);
            var target = f.Attr(f.Attr(aten, schema.Name), schema.Overload);
            var write = Invoke(x, target, attributes, true, temporary);
            var clone = f.Attr(f.Attr(aten, "clone"), "default");
            f.Invoke(graph, "output", f.Invoke(graph, "call_function", clone, f.Tuple([write])));
            var plan = compiler.Read(f, calls, module);
            if (!ReferenceEquals(plan.Region.Steps[1].Call?.Resolve(), schema) || !plan.TensorArguments.SequenceEqual([0]))
                throw new InvalidDataException("A reduction lost its FX signature.");
            var native = Invoke(source, target, attributes, false, storage);
            int budget = 2048;
            var reference = codec.Read(native, ref budget);
            Verify(reference, expected);
            var actual = executor.Execute(plan.Region, [input], default).Single();
            Verify(actual, expected);
            var a = MemoryMarshal.Cast<byte, float>(actual.Data);
            var b = MemoryMarshal.Cast<byte, float>(reference.Data);
            for (int i = 0; i < a.Length; i++)
                error = Math.Max(error, Math.Abs((double)a[i] - b[i]));
            values += a.Length;
            calls++;

            nint Invoke(nint operand, nint op, AtenArguments args, bool symbolic, nint destination = 0)
            {
                var keywords = f.Own(Api.PyDict_New());
                foreach (var argument in args.Values)
                {
                    var value = argument switch
                    {
                        AtenIntegers axes => f.Tuple(axes.Values.Select(i => f.Integer(checked((int)i))).ToArray()),
                        AtenInteger axis => f.Integer(checked((int)axis.Value)),
                        AtenFlag flag => f.Boolean(flag.Value),
                        AtenText text => f.String(text.Value),
                        AtenType { Value: ScalarType.Float32 } => f.Attr(torch, "float32"),
                        _ => throw new InvalidDataException("Unexpected reduction attribute.")
                    };
                    if (Api.PyDict_SetItemString(keywords, argument.Name, value) != 0) throw Frame.Failed();
                }
                if (destination != 0 && Api.PyDict_SetItemString(keywords, "out", destination) != 0)
                    throw Frame.Failed();
                return symbolic ? f.Invoke(graph, "call_function", op, f.Tuple([operand]), keywords) :
                    f.Own(Api.PyObject_Call(op, f.Tuple([operand]), keywords));
            }
        }
        if (calls != Count || error > 2e-6) throw new InvalidDataException("Incomplete or inaccurate reduction outputs.");
        Console.Error.WriteLine($"PASS {calls} private ATen reduction outputs, {values} FP32 values vs PyTorch " +
            $"and C# reference, maximum absolute error {error:G5}.");
    }

    private static (FxTensor Input, AtenArguments Allocation, AtenArguments Arguments, float[] Expected)
        Sample(LibrarySchema schema)
    {
        float[] numbers = [1, -2, 3, 4, .5f, -1];
        var input = new FxTensor(FxElementType.Float32, [2, 3], MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
        var arguments = new List<AtenArgument>();
        bool rows = false;
        foreach (var a in schema.Attributes)
        {
            switch (a.Name)
            {
                case "dim":
                    rows = schema.Name is not ("frobenius_norm" or "linalg_matrix_norm") &&
                        schema.Overload != "ord_str_out";
                    arguments.Add(a.List ? new AtenIntegers("dim", rows ? [-1] : [0, -1]) : new AtenInteger("dim", -1));
                    break;
                case "ord" when schema.Overload == "ord_str_out": arguments.Add(new AtenText("ord", "fro")); break;
                case "keepdim": arguments.Add(new AtenFlag("keepdim", false)); break;
                case "dtype": arguments.Add(new AtenType("dtype", ScalarType.Float32)); break;
                case "p": arguments.Add(new AtenInteger("p", 2)); break;
            }
        }
        AtenArguments allocation = rows ? new(new AtenIntegers("dim", [-1])) : new();
        float[] expected = rows ? [Reference(numbers[..3]), Reference(numbers[3..])] : [Reference(numbers)];
        return (input, allocation, new([.. arguments]), expected);

        float Reference(float[] data) => (float)(AtenOperations.Kind(schema) switch
        {
            OperationKind.ReduceSum => data.Sum(),
            OperationKind.ReduceMean => data.Average(),
            OperationKind.ReduceProd => data.Aggregate(1f, (a, b) => a * b),
            OperationKind.ReduceLogSumExp => Math.Log(data.Sum(x => Math.Exp(x))),
            OperationKind.ReduceL2 => Math.Sqrt(data.Sum(x => x * x)),
            _ => throw new InvalidDataException("Unexpected reduction.")
        });
    }

    private static void Verify(FxTensor output, float[] expected)
    {
        if (output.Type != FxElementType.Float32 || (expected.Length == 1 ? output.Shape.Length != 0 : output.Shape is not [2]))
            throw new InvalidDataException("Incorrect reduction output shape.");
        var actual = MemoryMarshal.Cast<byte, float>(output.Data);
        for (int i = 0; i < actual.Length; i++)
            if (!(Math.Abs(actual[i] - expected[i]) < 2e-6))
                throw new InvalidDataException("A reduction disagrees with the independent reference.");
    }
}
