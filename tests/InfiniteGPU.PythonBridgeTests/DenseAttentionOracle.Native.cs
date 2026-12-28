using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.TestHost;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class DenseAttentionOracle
{
    // Resolve the actual ATen overload in FX. Compare its dense projections to
    // independent CPU tensor expressions, including PyTorch's automatic derivatives.
    // This does not claim that a vendor library or its private reserve ran on this PC.
    internal static void Compare(nint torch, nint aten, FxCompiler compiler, List<string> failures)
    {
        int compared = 0;
        foreach (var (name, overload) in AtenOperations.Signatures)
        {
            if (AtenOperations.DenseAttentionArity(name) == 0) continue;
            var schema = AtenOperations.Resolve(name, overload)!;
            var stage = "example";
            try
            {
                var sample = Sample(name);
                using var f = new Frame();
                stage = "FX";
                var plan = Graph(f, torch, aten, compiler, schema, sample);
                stage = "binding";
                var binding = FxBinding.ForExecution(plan.Region, sample.Inputs, Budget, false, default);
                binding.Program.ValidateReachability();
                if (!plan.TupleResult || binding.Program.Steps.Length != sample.Expected.Length ||
                    binding.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, schema)))
                    throw new InvalidDataException("A fused attention target was not retained.");
                stage = "CPU expression";
                // The bridge normally executes under no_grad. Record the CPU
                // reference graph before the first score product and restore
                // the worker's incoming mode even if differentiation fails.
                var previous = f.Invoke(torch, "is_grad_enabled");
                try
                {
                    f.Invoke(torch, "set_grad_enabled", f.Boolean(name.EndsWith("_backward", StringComparison.Ordinal)));
                    Verify(sample.Expected, Reference(f, torch, schema, sample));
                }
                finally { f.Invoke(torch, "set_grad_enabled", previous); }
                ++compared;
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{name} {stage} ({error.GetType().Name})");
            }
        }
        Console.Error.WriteLine($"Compared {compared} fused attention FX overloads with CPU expressions and autograd.");
    }

    private static FxPlan Graph(Frame f, nint torch, nint aten, FxCompiler compiler, LibrarySchema schema, Example sample)
    {
        nint graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
        nint module = f.Invoke(f.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        nint target = f.Attr(f.Attr(aten, schema.Name), "default");
        nint none = f.Attr(f.Import("builtins"), "None");
        nint kwargs = f.Own(Api.PyDict_New());
        int count = 0;
        foreach (var input in schema.Inputs)
        {
            bool absent = AtenOperations.DenseAttentionMetadata(input.Name) || input.Name == "dropout_mask";
            Set(input.Name, absent ? none : f.Invoke(graph, "placeholder", f.String($"arg{count++}")));
        }
        if (count != sample.Inputs.Length) throw new InvalidDataException("Unexpected attention tensor count.");
        foreach (var arg in sample.Options.Values)
        {
            Set(arg.Name, arg switch
            {
                AtenInteger n => f.Integer(checked((int)n.Value)),
                AtenFlag flag => f.Boolean(flag.Value),
                AtenNumber n => f.Own(Api.PyFloat_FromDouble(n.Value)),
                AtenIntegers mask => f.Tuple([.. mask.Values.Select(v => f.Boolean(v == 1))]),
                _ => throw new InvalidDataException()
            });
        }
        var symbolic = f.Invoke(graph, "call_function", target, f.Tuple([]), kwargs);
        var get = f.Attr(f.Import("operator"), "getitem");
        nint Projection(int port) => f.Invoke(graph, "call_function", get, f.Tuple([symbolic, f.Integer(port)]));
        f.Invoke(graph, "output", f.Tuple([.. Enumerable.Range(0, sample.Expected.Length).Select(Projection)]));
        return compiler.Read(f, 0, module);

        void Set(string name, nint value)
        {
            if (Api.PyDict_SetItemString(kwargs, name, value) != 0) throw Frame.Failed();
        }
    }

    private static FxTensor[] Reference(Frame f, nint torch, LibrarySchema schema, Example sample)
    {
        string name = schema.Name;
        bool ordered = name is "_flash_attention_forward" or "_flash_attention_backward" or
            "_efficient_attention_forward" or "_efficient_attention_backward";
        bool column = name.Contains("cudnn", StringComparison.Ordinal);
        bool backward = name.EndsWith("_backward", StringComparison.Ordinal);
        bool biased = !name.Contains("flash", StringComparison.Ordinal);
        var codec = new Tensors(f, torch);
        int start = backward ? 1 : 0;
        nint Reorder(nint x) => ordered ? f.Invoke(x, "transpose", f.Integer(1), f.Integer(2)) : x;
        nint Input(int i, bool transpose = true)
        {
            var t = codec.Write(sample.Inputs[i]);
            if (transpose) t = Reorder(t);
            return backward ? f.Invoke(t, "requires_grad_", f.Boolean(true)) : t;
        }
        var q = Input(start);
        var k = Input(start + 1);
        var v = Input(start + 2);
        var scores = f.Invoke(q, "matmul", f.Invoke(k, "transpose", f.Integer(2), f.Integer(3)));
        scores = f.Invoke(scores, "mul", f.Own(Api.PyFloat_FromDouble(.5)));
        var bias = biased ? Input(backward && column ? 8 : start + 3, false) : 0;
        if (biased) scores = f.Invoke(scores, "add", bias);
        var weights = f.Invoke(scores, "softmax", f.Integer(-1));
        var context = f.Invoke(weights, "matmul", v);
        int remaining = Budget;
        FxTensor Read(nint tensor) => codec.Read(f.Invoke(tensor, "contiguous"), ref remaining);
        if (!backward)
        {
            var second = name.EndsWith("_math_for_mps", StringComparison.Ordinal) ? weights :
                f.Invoke(scores, "logsumexp", f.Integer(-1), f.Boolean(column));
            return [Read(Reorder(context)), Read(second)];
        }
        int count = sample.Expected.Length;
        var gradients = f.Invoke(f.Attr(torch, "autograd"), "grad", context,
            f.Tuple(count == 4 ? [q, k, v, bias] : [q, k, v]), Reorder(codec.Write(sample.Inputs[0])));
        return [.. Enumerable.Range(0, count).Select(i => Read(i < 3 ? Reorder(f.Item(gradients, i)) : f.Item(gradients, i)))];
    }
}
