using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int CellCalls = 11, CellsWrites = 4;
    internal static bool IsCell(LibrarySchema schema) =>
        AtenOperations.Kind(schema) is OperationKind.CellUpdate or OperationKind.CellAdjoint;

    // The gate offsets cancel in FP32, making all intermediate results and
    // both unequal rows of the bias gradients exactly representable.
    private static Sample CellSample(LibrarySchema schema)
    {
        var dy = F([2,1], 4,-2);
        var dc = F([2,1], 2,3);
        var withBias = new AtenArguments(new AtenFlag("has_bias", true));
        if (schema.Name.Contains("gru", StringComparison.Ordinal))
        {
            var x = F([2,3], 1,2,-1.5f, -2,3,-.5f);
            var h = F([2,3], -1,-2,2, 2,-3,0);
            var bx = F([3], 2,-1,1);
            var bh = F([3], -2,1,-1);
            var state = F([2,1], 1,-2);
            var saved = F([2,5], .5f,.5f,0,1,1, .5f,.5f,0,-2,-1);
            FxTensor[] results =
            [
                F([2,3], .5f,1,2, .25f,1,-1), F([2,3], .5f,1,1, .25f,1,-.5f),
                F([2,1], 2,-1), F([3], .75f,2,1), F([3], .75f,2,.5f)
            ];
            return schema.Name switch
            {
                "_thnn_fused_gru_cell" => new([x,h,state,bx,bh], new(), [F([2,1], .5f,-1), saved]),
                "_thnn_fused_gru_cell_backward" => new([dy,saved], withBias, results),
                _ => new([dy,x,h,state,bx,bh], new(), results)
            };
        }
        else
        {
            var x = F([2,4], 1,2,3,4, -1,2,-3,4);
            var h = F([2,4], -1,-2,-3,-4, 1,-2,3,-4);
            var bx = F([4], 1,2,-1,-2);
            var bh = F([4], -1,-2,1,2);
            var state = F([2,1], 0,0);
            var saved = F([2,4], .5f,.5f,0,.5f, .5f,.5f,0,.5f);
            var gates = F([2,4], 0,0,2,0, 0,0,1,0);
            var bias = F([4], 0,0,3,0);
            var dx = F([2,1], 2,1);
            FxTensor[] results = [gates, gates, dx, bias, bias];
            return schema.Name switch
            {
                "_thnn_fused_lstm_cell" => new([x,h,state,bx,bh], new(), [state,state,saved]),
                "_thnn_fused_lstm_cell_backward_impl" => new([dy,dc,state,state,saved], withBias, [gates,dx,bias]),
                "_thnn_fused_lstm_cell_backward" => new([dy,dc,state,state,saved], withBias, results),
                _ => new([dy,dc,x,h,bx,bh,state,state], new(), results)
            };
        }
    }

    // The exact FX call is lowered by the bridge. The fused backend entry
    // points require CUDA. Use CPU PyTorch composition and autograd as the
    // oracle, including validation of the saved tensors used by backward.
    private static nint FusedCellReference(Frame f, nint torch, Tensors codec, LibrarySchema schema,
        nint[] args, nint[] buffers)
    {
        bool gru = schema.Name.Contains("gru", StringComparison.Ordinal);
        bool derivative = schema.Name.Contains("backward", StringComparison.Ordinal);
        var forward = AtenOperations.Resolve(gru ? "_thnn_fused_gru_cell" : "_thnn_fused_lstm_cell", "")!;
        nint[] source = derivative ? [.. CellSample(forward).Inputs.Select(codec.Write)] : args;
        int previous = Api.PyObject_IsTrue(f.Invoke(torch, "is_grad_enabled"));
        if (previous < 0) throw Frame.Failed();
        try
        {
            f.Invoke(torch, "set_grad_enabled", f.Boolean(true));
            nint[] z = [.. source.Select(t => f.Invoke(f.Invoke(t, "detach"), "requires_grad_", f.Boolean(true)))];
            nint state = z[2], output, cell = 0, workspace;
            nint Add(nint a, nint b) => f.Invoke(torch, "add", a, b);
            nint Mul(nint a, nint b) => f.Invoke(torch, "mul", a, b);
            nint Sigmoid(nint a) => f.Invoke(torch, "sigmoid", a);
            nint Tanh(nint a) => f.Invoke(torch, "tanh", a);
            nint Pack(params nint[] items) => f.Invoke(torch, "cat", f.Tuple(items), f.Integer(1));
            if (gru)
            {
                var a = f.Invoke(torch, "chunk", Add(z[0], z[3]), f.Integer(3), f.Integer(1));
                var b = f.Invoke(torch, "chunk", Add(z[1], z[4]), f.Integer(3), f.Integer(1));
                var r = Sigmoid(Add(f.Item(a, 0), f.Item(b, 0)));
                var u = Sigmoid(Add(f.Item(a, 1), f.Item(b, 1)));
                var c = Tanh(Add(f.Item(a, 2), Mul(r, f.Item(b, 2))));
                output = f.Invoke(torch, "lerp", c, state, u);
                workspace = Pack(r, u, c, state, f.Item(b, 2));
            }
            else
            {
                var gates = f.Invoke(torch, "chunk", Add(Add(z[0], z[1]), Add(z[3], z[4])), f.Integer(4), f.Integer(1));
                var i = Sigmoid(f.Item(gates, 0));
                var forget = Sigmoid(f.Item(gates, 1));
                var c = Tanh(f.Item(gates, 2));
                var o = Sigmoid(f.Item(gates, 3));
                cell = Add(Mul(forget, state), Mul(i, c));
                output = Mul(o, Tanh(cell));
                workspace = Pack(i, forget, c, o);
            }
            nint results;
            if (derivative)
            {
                void Verify(nint actual, nint expected)
                {
                    if (Api.PyObject_IsTrue(f.Invoke(torch, "equal", actual, expected)) != 1)
                        throw new InvalidDataException("A derivative did not consume the actual saved cell state.");
                }
                Verify(workspace, args[^1]);
                if (!gru)
                {
                    Verify(state, args[2]);
                    Verify(cell, args[3]);
                }
                var gradients = f.Invoke(f.Attr(torch, "autograd"), "grad",
                    gru ? f.Tuple([output]) : f.Tuple([output,cell]), f.Tuple(z),
                    gru ? f.Tuple([args[0]]) : f.Tuple([args[0],args[1]]));
                results = schema.Name.EndsWith("_impl", StringComparison.Ordinal)
                    ? f.Tuple([f.Item(gradients, 0),f.Item(gradients, 2),f.Item(gradients, 3)]) : gradients;
            }
            else
                results = gru ? f.Tuple([output,workspace]) : f.Tuple([output,cell,workspace]);
            nint[] detached = [.. Enumerable.Range(0, Frame.Count(results)).Select(i => f.Invoke(f.Item(results, i), "detach"))];
            for (int i = 0; i < buffers.Length; ++i) f.Invoke(buffers[i], "copy_", detached[i]);
            Console.Error.WriteLine($"REFERENCE {schema.Signature} via CPU PyTorch " +
                (derivative ? "autograd.grad" : "gates") + " (fused kernel requires CUDA).");
            return f.Tuple(detached);
        }
        finally { f.Invoke(torch, "set_grad_enabled", f.Boolean(previous != 0)); }
    }
}
