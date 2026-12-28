using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int MomentCases = 3;
    internal static bool IsMoment(LibrarySchema schema) => schema.Name is
        "_native_batch_norm_legit_functional" or "_fused_rms_norm" or "_fused_rms_norm_backward";

    private static Sample MomentCase(LibrarySchema schema)
    {
        var epsilon = new AtenNumber("eps", 3);
        if (schema.Name == "_native_batch_norm_legit_functional")
            return new([F([2,2,2], -1,1,1,3, -1,1,1,3), F([2], 2,-4), F([2], 1,-1), F([2], 8,-6), F([2],4,8)],
                new(new AtenFlag("training", true), new AtenNumber("momentum", .75f), epsilon),
                [F([2,2,2], 0,2,1,-3, 0,2,1,-3), F([2], 0,2), F([2], .5f,.5f), F([2],2,0), F([2],2,3)]);
        var scale = F([2], 2,4);
        var x = F([2,2], 1,-1,1,-1);
        var inverse = F([2,1], .5f,.5f);
        var shape = new AtenIntegers("normalized_shape", [2]);
        if (schema.Name == "_fused_rms_norm")
            return new([x, scale], new(shape, epsilon), [F([2,2], 1,-2,1,-2), inverse]);
        return new([F([2,2], 1,2,-1,3), x, inverse, scale], new(shape, new AtenIntegers("output_mask", [1,1])),
            [F([2,2], 1.375f,3.625f,-.125f,5.125f), F([2],0,-2.5f)]);
    }

    // The pinned ATen backward is CUDA-only. Compare the same dense derivatives
    // with autograd on the composite CPU implementation of the forward call.
    private static nint RmsReference(Frame f, nint torch, nint[] args)
    {
        int previous = Api.PyObject_IsTrue(f.Invoke(torch, "is_grad_enabled"));
        if (previous < 0) throw Frame.Failed();
        try
        {
            f.Invoke(torch, "set_grad_enabled", f.Boolean(true));
            nint Leaf(nint value) => f.Invoke(f.Invoke(value, "detach"), "requires_grad_", f.Boolean(true));
            var x = Leaf(args[1]);
            var scale = Leaf(args[3]);
            var output = f.Invoke(f.Attr(f.Attr(torch, "nn"), "functional"), "rms_norm",
                x, f.Tuple([f.Integer(2)]), scale, f.Integer(3));
            Console.Error.WriteLine("REFERENCE _fused_rms_norm_backward through CPU torch.autograd.grad (named kernel requires CUDA).");
            return f.Invoke(f.Attr(torch, "autograd"), "grad", output, f.Tuple([x, scale]), args[0]);
        }
        finally { f.Invoke(torch, "set_grad_enabled", f.Boolean(previous != 0)); }
    }
}
