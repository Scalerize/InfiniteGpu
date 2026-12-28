using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ForwardDualOracle
{
    private static LibrarySchema Schema(string name, string overload = "") =>
        AtenOperations.Resolve(name, overload) ?? throw Invalid();

    private static FxTensor[] Inputs() => [Tensor([-1, 2, 4]), Tensor([2, -3, .25f])];
    private static FxTensor Tensor(float[] x) =>
        new(FxElementType.Float32, [x.Length], MemoryMarshal.AsBytes(x.AsSpan()).ToArray());
    private static bool Primal(string name) => name is "_fw_primal" or "_fw_primal_copy";

    private static void Check(string name, FxTensor result)
    {
        float[] expected = Primal(name) ? [-2, -6, 1] : [-3, -8, 18];
        if (result.Type != FxElementType.Float32 || result.Shape is not [3] ||
            !MemoryMarshal.Cast<byte, float>(result.Data.AsSpan()).SequenceEqual(expected)) throw Invalid();
    }

    internal static void Contracts()
    {
        var proof = new SignatureEvidence();
        foreach (var (name, overload) in AtenOperations.DualSignatures)
        {
            var schema = Schema(name, overload);
            proof.Verify(schema, () =>
            {
                var inputs = Inputs();
                List<FxStep> steps = [];
                var graph = new FxForwardDual(2, steps);
                int? destination = null;
                if (schema.WritesState)
                {
                    destination = 2;
                    steps.Add(new(FxOp.Aten, 0, Call: new("clone", "", [0], new())));
                }
                FxForwardDual.CheckInputs(inputs[0].Specification(), inputs[1].Specification());
                bool make = name.StartsWith("_make_dual", StringComparison.Ordinal);
                var pair = graph.Project(make ? schema : Schema("_make_dual"), new(0, 1), 0, make ? destination : null);
                if (Primal(name))
                {
                    var x = graph.Project(schema, pair, 0, destination);
                    steps.Add(new(FxOp.Multiply, x.Primal, 1));
                }
                else
                {
                    var square = graph.Binary(FxOp.Multiply, pair, pair);
                    var y = graph.Project(make ? Schema("_unpack_dual") : schema, square, 0);
                    steps.Add(new(FxOp.Add, y.Primal, y.Tangent));
                }
                var program = new FxRegion(31, 2, steps, [steps.Count + 1]);
                Check(name, new FxRegionExecutor(proof.For(schema), default, 16384).Execute(program, inputs, default).Single());
                try { graph.Project(schema, pair, 1, destination); }
                catch (NotSupportedException) { return; }
                throw Invalid();
            });
        }
        proof.Complete(nameof(ForwardDualOracle));
    }

    internal static void Compare(nint torch, nint aten, FxCompiler compiler, List<string> failures)
    {
        foreach (var (name, overload) in AtenOperations.DualSignatures)
        {
            string stage = "FX";
            try
            {
                using var f = new Frame();
                nint graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
                nint module = f.Invoke(f.Import("types"), "SimpleNamespace");
                Frame.Set(module, "graph", graph);
                var codec = new Tensors(f, torch);
                nint[] tensors = Inputs().Select(codec.Write).ToArray();
                var scope = f.Import("builtins");
                var none = f.Attr(scope, "None");
                nint get = f.Attr(f.Import("operator"), "getitem");
                nint operation = Target(name, overload);
                nint Target(string key, string member = "") =>
                    f.Attr(f.Attr(aten, key), member.Length == 0 ? "default" : member);

                nint Evaluate(nint x, nint dx, bool symbolic)
                {
                    // Copying a dual through a generated view_copy wrapper is not
                    // itself forward-differentiable on the pinned CPU wheel.
                    // Copy the two real components before entering the native
                    // dual, or the real primal after extracting it. The FX graph
                    // below always retains the exact requested copy overload.
                    nint Copy(nint value, bool write)
                    {
                        nint storage = f.Invoke(value, "clone");
                        if (Frame.Int64(f.Invoke(storage, "is_set_to", value)) != 0) throw Invalid();
                        if (!write) return storage;
                        f.Invoke(storage, "zero_");
                        var result = f.Invoke(storage, "copy_", value);
                        if (result != storage || Frame.Int64(f.Invoke(torch, "equal", storage, value)) != 1)
                            throw Invalid();
                        return storage;
                    }

                    nint Call(nint fn, params nint[] values)
                    {
                        var keywords = f.Own(Api.PyDict_New());
                        if (fn == operation && overload == "out" &&
                            Api.PyDict_SetItemString(keywords, "out", Call(Target("clone"), x)) != 0) throw Frame.Failed();
                        var args = f.Tuple(values);
                        return symbolic ? f.Invoke(graph, "call_function", fn, args, keywords)
                            : f.Own(Api.PyObject_Call(fn, args, keywords));
                    }

                    nint zero = f.Integer(0);
                    bool make = name.StartsWith("_make_dual", StringComparison.Ordinal);
                    var dual = !symbolic && name == "_make_dual_copy"
                        ? Call(Target("_make_dual"), Copy(x, overload == "out"), Copy(dx, false), zero)
                        : Call(make ? operation : Target("_make_dual"), x, dx, zero);
                    if (Primal(name))
                    {
                        var primal = !symbolic && name == "_fw_primal_copy"
                            ? Copy(Call(Target("_fw_primal"), dual, zero), overload == "out")
                            : Call(operation, dual, zero);
                        return Call(Target("mul", "Tensor"), primal, dx);
                    }
                    nint square = Call(Target("mul", "Tensor"), dual, dual);
                    nint pair = Call(name == "_unpack_dual" ? operation : Target("_unpack_dual"), square, zero);
                    return Call(Target("add", "Tensor"), Call(get, pair, zero), Call(get, pair, f.Integer(1)));
                }

                var output = Evaluate(f.Invoke(graph, "placeholder", f.String("x")),
                    f.Invoke(graph, "placeholder", f.String("tangent")), true);
                f.Invoke(graph, "output", output);
                var live = new FxArguments(f, torch, f.Tuple(tensors), compiler.Scalars, default);
                var plan = compiler.TryRead(f, 31, module, default, live: live) ?? throw Invalid();
                var binding = FxBinding.ForExecution(plan.Region, Inputs(), 16384, false, default);
                binding.Program.ValidateReachability();
                var executor = new FxRegionExecutor(new RegionRuntime([OrtRegionBackend.Cpu(1)]), default, 16384);
                var actual = executor.Execute(plan.Region, Inputs(), default).Single();
                Check(name, actual);
                stage = "forward gradients";
                var level = f.Invoke(f.Attr(f.Attr(torch, "autograd"), "forward_ad"), "dual_level");
                f.Invoke(level, "__enter__");
                try
                {
                    int budget = 1 << 20;
                    var reference = codec.Read(Evaluate(tensors[0], tensors[1], false), ref budget);
                    Check(name, reference);
                    if (!actual.Data.AsSpan().SequenceEqual(reference.Data)) throw Invalid();
                    if (name.EndsWith("_copy", StringComparison.Ordinal))
                        Console.Error.WriteLine($"{name}.{overload}: exact FX graph vs PyTorch CPU component copies + forward AD.");
                }
                finally { f.Invoke(level, "__exit__", none, none, none); }
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{name}.{overload} {stage} ({error.GetType().Name})");
            }
        }
    }

    private static InvalidDataException Invalid() => new("Forward-mode derivative mismatch.");
}
