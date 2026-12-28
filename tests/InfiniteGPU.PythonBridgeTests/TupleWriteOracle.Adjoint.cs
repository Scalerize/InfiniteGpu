using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int AdjointCases = 12;
    internal const int AdjointWrites = 6;
    internal static bool IsAdjoint(LibrarySchema schema) => schema.Name is "conv_tbc" or
        "conv_tbc_backward" or "linear_backward" or "matmul_backward" or "_slow_conv2d_backward" or
        "convolution_backward";

    private static Sample AdjointExample(LibrarySchema schema)
    {
        if (schema.Name is "linear_backward" or "matmul_backward")
        {
            // X=[2,3], W=[4,3] (linear) or [3,4], dY=[2,4].
            var x = F([2,3], 1, 2, -3, 0, 1, 2);
            var dy = F([2,4], 1, 0, -1, 2, -1, 3, 0, 1);
            var dx = F([2,3], 3, -2, 1, 0, 2, 1);
            if (schema.Name == "linear_backward")
            {
                var w = F([4,3], 1,0,0, 0,1,0, 0,0,1, 1,-1,1);
                var dw = F([4,3], 1,1,-5, 0,3,6, -1,-2,3, 2,5,-4);
                return new([x,dy,w], new(new AtenIntegers("output_mask", [1,1,1])), [dx,dw,F([4], 0,3,-1,3)]);
            }
            var b = F([3,4], 1,0,0,1, 0,1,0,-1, 0,0,1,1);
            var db = F([3,4], 1,0,-1,2, 1,3,-2,5, -5,6,3,-4);
            return new([dy,x,b], new(new AtenIntegers("mask", [1,1])), [dx, db]);
        }
        const int time = 4, batch = 2, channels = 2, outputs = 3, kernel = 3;
        bool temporal = schema.Name.StartsWith("conv_tbc", StringComparison.Ordinal);
        var image = Series(time * batch * channels, 7);
        var weight = Series(kernel * channels * outputs, 5);
        var bias = Series(outputs, 3);
        var derivative = Series(time * batch * outputs, 4);
        var forward = new float[derivative.Length];
        var imageGradient = new float[image.Length];
        var weightGradient = new float[weight.Length];
        var biasGradient = new float[bias.Length];
        for (int n = 0; n < batch; ++n)
        for (int t = 0; t < time; ++t)
        for (int j = 0; j < outputs; ++j)
        {
            int y = temporal ? (t * batch + n) * outputs + j : (n * outputs + j) * time + t;
            forward[y] = bias[j];
            biasGradient[j] += derivative[y];
            for (int k = 0; k < kernel; ++k)
            for (int i = 0; i < channels; ++i)
            {
                int s = t + k - 1;
                if ((uint)s >= time) continue;
                int a = temporal ? (s * batch + n) * channels + i : (n * channels + i) * time + s;
                int b = temporal ? (k * channels + i) * outputs + j : (j * channels + i) * kernel + k;
                forward[y] += image[a] * weight[b];
                imageGradient[a] += derivative[y] * weight[b];
                weightGradient[b] += derivative[y] * image[a];
            }
        }
        int[] xi = temporal ? [time,batch,channels] : [batch,channels,1,time];
        int[] wi = temporal ? [kernel,channels,outputs] : [outputs,channels,1,kernel];
        int[] yi = temporal ? [time,batch,outputs] : [batch,outputs,1,time];
        if (schema.Name == "conv_tbc")
            return new([F(xi,image), F(wi,weight), F([outputs],bias)], new(new AtenInteger("pad", 1)), [F(yi,forward)]);
        FxTensor[] operands = [F(yi,derivative), F(xi,image), F(wi,weight)];
        var mask = new AtenIntegers("output_mask", [1,1,1]);
        var stride = new AtenIntegers("stride", [1,1]);
        var padding = new AtenIntegers("padding", [0,1]);
        AtenArguments args;
        if (temporal)
        {
            operands = [..operands, F([outputs],bias)];
            args = new(new AtenInteger("pad", 1));
        }
        else if (schema.Name == "_slow_conv2d_backward")
            args = schema.Overload == "grad_input"
                ? new(new AtenIntegers("kernel_size", [1,kernel]), stride, padding)
                : new(new AtenIntegers("kernel_size", [1,kernel]), stride, padding, mask);
        else
            args = new(new AtenIntegers("bias_sizes", [outputs]), stride, padding, new AtenIntegers("dilation", [1,1]),
                new AtenFlag("transposed", false), new AtenIntegers("output_padding", [0,0]), new AtenInteger("groups", 1), mask);
        return new(operands, args, [F(xi,imageGradient), F(wi,weightGradient), F([outputs],biasGradient)]);

        static float[] Series(int count, int modulus) =>
            [.. Enumerable.Range(0,count).Select(i => (float)((i + 1) % modulus - modulus / 2))];
    }

    // At 2.10 the CPU dispatcher exposes the named product backwards for NestedTensor,
    // not ordinary dense matrices. Keep their exact schemas in FX and obtain the dense
    // reference, including its values before the destination copy, with autograd.
    private static nint ProductReference(Frame f, nint torch, LibrarySchema schema, nint[] args, nint[] buffers)
    {
        bool linear = schema.Name == "linear_backward";
        int previous = Api.PyObject_IsTrue(f.Invoke(torch, "is_grad_enabled"));
        if (previous < 0) throw Frame.Failed();
        try
        {
            f.Invoke(torch, "set_grad_enabled", f.Boolean(true));
            nint Leaf(nint value) => f.Invoke(f.Invoke(value, "detach"), "requires_grad_", f.Boolean(true));
            var x = Leaf(args[linear ? 0 : 1]);
            var weight = Leaf(args[2]);
            var leaves = new List<nint> { x, weight };
            nint product;
            if (linear)
            {
                var bias = Leaf(f.Invoke(torch, "zeros", f.Integer(4)));
                leaves.Add(bias);
                product = f.Invoke(f.Attr(f.Attr(torch, "nn"), "functional"), "linear", x, weight, bias);
            }
            else product = f.Invoke(torch, "matmul", x, weight);
            nint gradients = f.Invoke(f.Attr(torch, "autograd"), "grad", product, f.Tuple([.. leaves]), args[linear ? 1 : 0]);
            for (int i = 0; i < buffers.Length; ++i) f.Invoke(buffers[i], "copy_", f.Item(gradients, i));
            Console.Error.WriteLine($"REFERENCE {schema.Signature} through dense torch.autograd.grad (no direct CPU kernel).");
            return gradients;
        }
        finally { f.Invoke(torch, "set_grad_enabled", f.Boolean(previous != 0)); }
    }
}
