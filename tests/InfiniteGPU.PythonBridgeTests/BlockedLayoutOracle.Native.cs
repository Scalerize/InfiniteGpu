using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class BlockedLayoutOracle
{
    internal static void Run(string runtime, string model, bool derivatives = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var f = new Frame();
        var torch = f.Import("torch");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var getItem = f.Attr(f.Import("operator"), "getitem");
        var codec = new Tensors(f, torch);
        var compiler = new FxCompiler(f, torch);
        var backend = f.Attr(f.Attr(torch, "backends"), "mkldnn");
        bool available = Frame.Int64(f.Invoke(backend, "is_available")) != 0;
        int checkedCount = 0, assembled = 0;
        string[] cases = derivatives ?
        [
            "mkldnn_max_pool2d_backward", "mkldnn_max_pool2d_backward.out",
            "mkldnn_max_pool3d_backward", "mkldnn_max_pool3d_backward.out",
            "mkldnn_linear_backward.out", "mkldnn_linear_backward_weights.out"
        ] : new string[]
        {
            "to_mkldnn",
            "to_mkldnn.out",
            "_mkldnn_reshape",
            "_mkldnn_reshape.out",
            "_mkldnn_transpose",
            "_mkldnn_transpose.out",
            "_mkldnn_transpose_",
            "mkldnn_linear",
            "mkldnn_linear.out",
            "mkldnn_convolution",
            "mkldnn_convolution.out",
            "mkldnn_max_pool2d",
            "mkldnn_max_pool2d.out",
            "mkldnn_max_pool3d",
            "mkldnn_max_pool3d.out",
            "mkldnn_adaptive_avg_pool2d",
            "mkldnn_adaptive_avg_pool2d.out",
            "mkldnn_adaptive_avg_pool2d_backward",
            "mkldnn_adaptive_avg_pool2d_backward.out",
            "mkldnn_linear_backward_input",
            "mkldnn_linear_backward_input.out",
            "mkldnn_linear_backward",
            "mkldnn_linear_backward_weights",
            "to_mkldnn_backward",
            "mkldnn_reorder_conv2d_weight",
            "mkldnn_reorder_conv2d_weight.out",
            "mkldnn_reorder_conv3d_weight",
            "mkldnn_reorder_conv3d_weight.out",
        };
        foreach (var signature in cases)
        {
            string[] id = signature.Split('.');
            var schema = AtenOperations.Resolve(id[0], id.Length == 1 ? "" : id[1]) ??
                throw new InvalidDataException("A blocked signature is missing.");
            var scenario = Create(schema);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var symbols = scenario.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String("x" + i))).ToList();
            var values = scenario.Inputs.Select(codec.Write).ToList();
            bool composed = !available;
            nint tupleNode = 0, tupleValue = 0;
            foreach (var step in scenario.Region.Steps)
            {
                var call = step.Call!;
                var source = call.Resolve();
                if (call.Output == 0)
                {
                    var op = f.Attr(f.Attr(aten, call.Name), call.Overload.Length == 0 ? "default" : call.Overload);
                    tupleNode = f.Invoke(graph, "call_function", op, f.Tuple([]), Settings(f, call, symbols));
                    if (available && call.Name == "_mkldnn_transpose_")
                    {
                        // ATen rejects the mutation. Check the same logical permutation out of place.
                        var functional = call with { Name = "_mkldnn_transpose" };
                        var target = f.Attr(f.Attr(aten, functional.Name), "default");
                        tupleValue = f.Own(Api.PyObject_Call(target, f.Tuple([]), Settings(f, functional, values)));
                        composed = true;
                    }
                    else if (available)
                    {
                        tupleValue = derivatives && call.Name is ("mkldnn_max_pool2d" or "mkldnn_max_pool3d")
                            ? SavePositions(f, torch, op, call, values)
                            : Api.PyObject_Call(op, f.Tuple([]), Settings(f, call, values));
                        if (tupleValue != 0) _ = f.Own(tupleValue);
                        else
                        {
                            var error = f.Own(Api.PyErr_GetRaisedException());
                            var builtins = f.Import("builtins");
                            // Generated wrappers may require resize_ on blocked
                            // storage, which is not registered on every CPU build.
                            if (!source.WritesState ||
                                Frame.Int64(f.Call(f.Attr(builtins, "isinstance"), error, f.Attr(builtins, "NotImplementedError"))) != 1)
                                throw new InvalidDataException($"Unsupported native blocked call {signature} at {call.Name}.");
                            var pure = call with { Overload = "", Slots = call.Slots[..^source.Outputs.Length] };
                            var function = f.Attr(f.Attr(aten, pure.Name), "default");
                            var result = f.Own(Api.PyObject_Call(function, f.Tuple([]), Settings(f, pure, values)));
                            tupleValue = CopyResult(f, call, values, result);
                            composed = true;
                        }
                    }
                    else tupleValue = DenseReference(f, torch, aten, call, values);
                }
                bool projected = source.Outputs.Length > 1;
                symbols.Add(projected ? f.Invoke(graph, "call_function", getItem,
                    f.Tuple([tupleNode, f.Integer(call.Output)])) : tupleNode);
                values.Add(projected ? f.Item(tupleValue, call.Output) : tupleValue);
            }
            var outputs = scenario.Region.Outputs;
            f.Invoke(graph, "output", f.Tuple([.. outputs.Select(i => symbols[i])]));
            var program = compiler.Read(f, checkedCount, module).Region;
            if (program.Steps.Count != scenario.Region.Steps.Count)
                throw new InvalidDataException("An FX layout step was lost.");
            int budget = 1 << 20;
            var expected = new FxTensor[outputs.Count];
            for (int j = 0; j < expected.Length; ++j) expected[j] = codec.Read(values[outputs[j]], ref budget);
            Compare(expected, scenario.Outputs);
            var actual = executor.Execute(program, scenario.Inputs, default);
            Compare([.. actual], expected);
            if (composed) ++assembled;
            ++checkedCount;
            Console.Error.WriteLine($"PASS blocked FP32 {signature} reference " +
                (!available ? "PyTorch dense" : composed ? "PyTorch oneDNN + copy" : "PyTorch oneDNN direct"));
        }
        if (checkedCount != (derivatives ? Adjoints : Count)) throw new InvalidDataException("Missing blocked tensor cases.");
        Console.Error.WriteLine($"PASS {checkedCount} blocked calls with {assembled} composed references.");
    }

    // The native forward only retains its workspace while tracking gradients.
    // It must survive until the backward operation, without escaping the oracle.
    private static nint SavePositions(Frame f, nint torch, nint op, FxAtenCall call, List<nint> ports)
    {
        nint input = ports[call.Slots[0]];
        long previous = Frame.Int64(f.Invoke(torch, "is_grad_enabled"));
        try
        {
            f.Invoke(torch, "set_grad_enabled", f.Boolean(true));
            f.Invoke(input, "requires_grad_", f.Boolean(true));
            var value = Api.PyObject_Call(op, f.Tuple([]), Settings(f, call, ports));
            if (value == 0) throw Frame.Failed();
            return value;
        }
        finally
        {
            f.Invoke(input, "requires_grad_", f.Boolean(false));
            f.Invoke(torch, "set_grad_enabled", f.Boolean(previous != 0));
        }
    }

    private static nint CopyResult(Frame f, FxAtenCall call, List<nint> ports, nint result)
    {
        int n = call.Resolve().Outputs.Length;
        if (n == 1) return f.Invoke(ports[call.Slots[^1]], "copy_", result);
        var tuple = new nint[n];
        for (int i = 0; i < n; ++i)
            tuple[i] = f.Invoke(ports[call.Slots[call.Slots.Length - n + i]], "copy_", f.Item(result, i));
        return f.Tuple(tuple);
    }

    private static nint Settings(Frame f, FxAtenCall call, List<nint> ports)
    {
        var kwargs = f.Own(Api.PyDict_New());
        var schema = call.Resolve();
        for (int i = 0; i < call.Slots.Length; ++i)
            Put(schema.Inputs[i].Name, ports[call.Slots[i]]);
        foreach (var arg in call.Arguments.Values)
            Put(arg.Name, arg switch
            {
                AtenFlag flag => f.Boolean(flag.Value),
                AtenInteger n => f.Integer((int)n.Value),
                AtenIntegers { Name: "output_mask" } flags => f.Tuple([.. flags.Values.Select(n => f.Boolean(n != 0))]),
                AtenIntegers axes => f.Tuple([.. axes.Values.Select(n => f.Integer((int)n))]),
                _ => throw new InvalidDataException("Unknown blocked tensor setting.")
            });
        return kwargs;

        void Put(string name, nint value)
        {
            if (Api.PyDict_SetItemString(kwargs, name, value) != 0) throw Frame.Failed();
        }
    }

    private static nint DenseReference(Frame f, nint torch, nint aten, FxAtenCall call, List<nint> values)
    {
        nint X(int i) => values[call.Slots[i]];
        nint Pair(int x) => f.Tuple([f.Integer(x), f.Integer(x)]);
        nint Axis(int x) => call.Name is "mkldnn_max_pool3d" or "mkldnn_max_pool3d_backward"
            ? f.Tuple([f.Integer(x), f.Integer(x), f.Integer(x)]) : Pair(x);
        nint PoolDerivative(string op)
        {
            nint input = X(2);
            var pair = f.Invoke(aten, op, input, Axis(3), Axis(1), Axis(1), Axis(1), f.Boolean(false));
            if (Frame.Int64(f.Invoke(torch, "equal", f.Item(pair, 0), X(1))) != 1)
                throw new InvalidDataException("Forward pooling workspace differs from its logical values.");
            return f.Invoke(aten, op + "_backward", X(0), input, Axis(3), Axis(1), Axis(1), Axis(1),
                f.Boolean(false), f.Item(pair, 1));
        }
        nint T(int x) => f.Invoke(X(x), "t");
        nint Product(nint a, nint b) => f.Invoke(torch, "matmul", a, b);
        var y = call.Name switch
        {
            "clone" => f.Invoke(X(0), "clone"),
            "new_zeros" => f.Invoke(X(0), "new_zeros", f.Tuple([f.Integer(3)])),
            "mkldnn_max_pool2d_backward" => PoolDerivative("max_pool2d_with_indices"),
            "mkldnn_max_pool3d_backward" => PoolDerivative("max_pool3d_with_indices"),
            "mkldnn_reorder_conv2d_weight" or "mkldnn_reorder_conv3d_weight" or
            "to_mkldnn" or "to_mkldnn_backward" or "to_dense" => f.Invoke(X(0), "clone"),
            "_mkldnn_reshape" => f.Invoke(X(0), "reshape", f.Tuple([.. ((AtenIntegers)call.Arguments.Values[0])
                .Values.Select(n => f.Integer((int)n))])),
            "_mkldnn_transpose" or "_mkldnn_transpose_" => T(0),
            "mkldnn_linear" => f.Invoke(aten, "linear", X(0), X(1), X(2)),
            "mkldnn_linear_backward_input" => Product(X(0), X(1)),
            "mkldnn_linear_backward" => f.Tuple([Product(X(1), X(2)), Product(T(1), X(0)), f.Invoke(X(1), "sum", f.Integer(0))]),
            "mkldnn_linear_backward_weights" => f.Tuple([Product(T(0), X(1)), f.Invoke(X(0), "sum", f.Integer(0))]),
            "mkldnn_convolution" => f.Invoke(aten, "conv2d", X(0), X(1), X(2), Pair(1), Pair(1), Pair(1), f.Integer(1)),
            "mkldnn_max_pool2d" or "mkldnn_max_pool3d" => f.Invoke(aten, call.Name["mkldnn_".Length..],
                X(0), Axis(3), Axis(1), Axis(1), Axis(1), f.Boolean(false)),
            "mkldnn_adaptive_avg_pool2d" => f.Invoke(aten, "adaptive_avg_pool2d", X(0), Pair(call.Overload == "out" ? 4 : 2)),
            "mkldnn_adaptive_avg_pool2d_backward" => f.Invoke(aten, "_adaptive_avg_pool2d_backward", X(0), X(1)),
            _ => throw new InvalidDataException("Unknown dense reference.")
        };
        return call.Overload == "out" ? CopyResult(f, call, values, y) : y;
    }
}

