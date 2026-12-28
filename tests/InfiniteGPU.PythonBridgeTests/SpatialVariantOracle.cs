using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridgeTests;

internal static class SpatialVariantOracle
{
    internal const int Calls = 11, Destinations = 6;
    internal static bool Composed(LibrarySchema s) => s.Name == "_nnpack_spatial_convolution" ||
        s is { Name: "_conv_depthwise2d" or "conv_depthwise3d", Overload: "out" };
    internal static bool Matches(LibrarySchema s) => Composed(s) || s.Name is "resize" or "resize_as" ||
        s is { Name: "_grid_sampler_2d_cpu_fallback", Overload: "out" } or { Name: "_convolution", Overload: "deprecated" };
    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema) =>
        TensorOracle.Exercise(runtime, schema, Cases(schema));
    internal static void Run(string runtime, string model) =>
        TensorOracle.Run(runtime, model, "spatial variants (7 direct, 4 equivalent CPU convolutions)", Calls, Matches, Cases);

    // Direct depthwise .out is CUDA-only. NNPACK is optional in the PyTorch
    // wheel. Exercise those four exact FX signatures against ATen's CPU
    // grouped convolution and an independent formula, without a vendor claim.
    internal static nint Reference(Frame f, nint aten, nint[] tensors, LibrarySchema schema, AtenArguments args)
    {
        bool volume = schema.Name == "conv_depthwise3d";
        int rank = volume ? 3 : 2;
        int groups = schema.Name == "_nnpack_spatial_convolution" ? 1 : 2;
        nint Axes(string name, int fallback) =>
            f.Tuple([.. (args.Values.OfType<AtenIntegers>().FirstOrDefault(a => a.Name == name)?.Values ??
                [.. Enumerable.Repeat((long)fallback, rank)]).Select(x => f.Integer(checked((int)x)))]);
        nint result = f.Invoke(aten, volume ? "conv3d" : "conv2d", tensors[0], tensors[1], tensors[2],
            Axes("stride", 1), Axes("padding", 0), Axes("dilation", 1), f.Integer(groups));
        Console.Error.WriteLine($"Reference {schema.Name}.{schema.Overload}: composed CPU convolution with {groups} groups.");
        return schema.WritesState ? f.Invoke(f.Invoke(tensors[0], "clone"), "copy_", result) : result;
    }

    private static IEnumerable<TensorCase> Cases(LibrarySchema schema)
    {
        static FxTensor F(int[] shape, params float[] data) =>
            new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        if (schema.Name is "resize" or "resize_as")
        {
            float[] values = [1, -2, 0, -0f, 4, 8];
            var x = F([2,3],values);
            yield return schema.Name == "resize"
                ? new([x],new(new AtenIntegers("size",[3,2])),values,[3,2],SignedZero:true)
                : new([x,F([3,2],1,2,3,4,5,6)],new(),values,[3,2],SignedZero:true);
            yield break;
        }
        if (schema.Name == "_grid_sampler_2d_cpu_fallback")
        {
            yield return new([F([1,1,2,2],-3,-1,1,5), F([1,2,2,2],0,0,-1,-1,1,1,0,1)],
                new(new AtenInteger("interpolation_mode",0), new AtenInteger("padding_mode",0),
                    new AtenFlag("align_corners",true)), [.5f,-3,5,3]);
            yield break;
        }
        bool volume = schema.Name == "conv_depthwise3d";
        bool depthwise = schema.Name is "_conv_depthwise2d" or "conv_depthwise3d";
        int rank = volume ? 3 : 2;
        float[] data = [1,-2,3,4,-1,0, 3,5,-2,6,1,7];
        int[] shape = volume ? [1,2,1,2,3] : [1,2,2,3];
        int[] kernel = [2,depthwise ? 1 : 2,.. Enumerable.Repeat(1,rank)];
        var axis = new AtenIntegers("stride", [.. Enumerable.Repeat(1L,rank)]);
        var zero = new AtenIntegers("padding", [.. Enumerable.Repeat(0L,rank)]);
        float[] expected = new float[data.Length];
        for (int i = 0; i < 6; ++i)
        {
            expected[i] = 2 * data[i] - (depthwise ? 0 : data[i + 6]) - 1;
            expected[i + 6] = (depthwise ? -data[i + 6] : data[i] + 3 * data[i + 6]) + 2;
        }
        foreach (bool transposed in schema.Name == "_convolution" ? new[] { false, true } : new[] { false })
        {
            var weight = F(kernel, depthwise ? [2,-1] : transposed ? [2,1,-1,3] : [2,-1,1,3]);
            List<AtenArgument> attrs = [axis, zero];
            if (depthwise) attrs.Add(axis with { Name = "kernel_size" });
            if (schema.Name != "_nnpack_spatial_convolution") attrs.Add(axis with { Name = "dilation" });
            if (schema.Name == "_convolution")
                attrs.AddRange([new AtenFlag("transposed",transposed),zero with { Name = "output_padding" },
                    new AtenInteger("groups",1),new AtenFlag("benchmark",false),
                    new AtenFlag("deterministic",false),new AtenFlag("cudnn_enabled",false)]);
            yield return new TensorCase([F(shape,data),weight,F([2],-1,2)],new([.. attrs]),expected)
            {
                ResolvedKind = transposed ? OperationKind.ConvTranspose : OperationKind.Conv
            };
        }
    }
}
