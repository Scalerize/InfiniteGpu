using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int SpatialCalls = 37, SpatialWrites = 17;

    private static Sample SpatialCase(LibrarySchema schema)
    {
        string name = schema.Name;
        if (name is "cudnn_affine_grid_generator" or "cudnn_affine_grid_generator_backward")
        {
            var args = new AtenArguments(new AtenInteger("N",1),new AtenInteger("C",1),
                new AtenInteger("H",2),new AtenInteger("W",2));
            return name == "cudnn_affine_grid_generator"
                ? new([F([1,2,3],2,0,1,0,.5f,-1)],args,[F([1,2,2,2],-1,-1.5f,3,-1.5f,-1,-.5f,3,-.5f)])
                : new([F([1,2,2,2],1,2,3,4,5,6,7,8)],args,[F([1,2,3],4,8,16,4,8,20)]);
        }
        if (name is "cudnn_grid_sampler" or "cudnn_grid_sampler_backward")
        {
            var x = F([1,1,2,2],1,2,3,4);
            var grid = F([1,1,2,2],-.5f,-.5f,.5f,.5f);
            return name == "cudnn_grid_sampler" ? new([x,grid],new(),[F([1,1,1,2],1.75f,3.25f)]) :
                new([x,grid,F([1,1,1,2],2,-1)],new(),
                    [F([1,1,2,2],1.0625f,.1875f,.1875f,-.4375f),F([1,1,2,2],1,2,-.5f,-1)]);
        }

        int[] shape = [1,2,2,2], kernel = [2,1,1,1];
        float[] data = [-2,-1,1,2,3,4,-3,-2];
        float[] seed = [1,2,-1,3,1,0,2,-1];
        var input = F(shape, data);
        var weight = F(kernel, 2,-1);
        var dy = F(shape, seed);
        bool hasBias = schema.Inputs.Any(p => p.Name == "bias");
        bool add = name.EndsWith("_add_relu", StringComparison.Ordinal);
        bool activation = name.EndsWith("_relu", StringComparison.Ordinal);
        bool doubleBackward = name == "_convolution_double_backward";
        var argsList = new List<AtenArgument>();
        foreach (var attribute in schema.Attributes)
            argsList.Add(attribute.Name switch
            {
                "groups" => new AtenInteger("groups",2),
                "stride" or "dilation" => new AtenIntegers(attribute.Name,[1,1]),
                "padding" or "output_padding" => new AtenIntegers(attribute.Name,[0,0]),
                "alpha" => new AtenNumber("alpha", .5),
                "output_mask" => new AtenIntegers("output_mask", schema.Outputs.Length == 2 ? [1,1] : [1,1,1]),
                "transposed" or "benchmark" or "deterministic" or "allow_tf32" => new AtenFlag(attribute.Name,false),
                _ => throw new InvalidDataException("Unknown convolution option.")
            });
        var options = new AtenArguments([.. argsList]);
        if (doubleBackward)
        {
            var ggI = F(shape,[.. Enumerable.Repeat(1f, 8)]);
            var ggW = F(kernel,-2,3);
            var ggb = F([2],-1,2);
            return new([ggI,ggW,ggb,dy,weight,input], options,
            [
                F(shape,[.. data.Select((v,i) => 1 + v * (i < 4 ? -2 : 3))]),
                F(shape,[.. seed.Select((v,i) => v * (i < 4 ? -2 : 3))]),
                F(kernel,5,2)
            ]);
        }
        if (name is "mps_convolution_backward" or "mps_convolution_transpose_backward" or "convolution_backward_overrideable")
        {
            var dx = F(shape,[.. seed.Select((v,i) => v * (i < 4 ? 2 : -1))]);
            var dw = F(kernel,1,-1);
            return new(name == "convolution_backward_overrideable" ? [dy,input,weight] : [input,dy,weight],
                options, schema.Outputs.Length == 2 ? [dx,dw] : [dx,dw,F([2],5,2)]);
        }
        var values = new List<FxTensor> { input, weight };
        if (add) values.Add(dy);
        if (hasBias) values.Add(F([2],1,-2));
        float[] expected = new float[data.Length];
        for (int i = 0; i < expected.Length; ++i)
        {
            float v = data[i] * (i < 4 ? 2 : -1) + (hasBias ? i < 4 ? 1 : -2 : 0) + (add ? seed[i] * .5f : 0);
            expected[i] = activation ? MathF.Max(0, v) : v;
        }
        return new([.. values], options, [F(shape,expected)]);
    }

    // Exact platform schemas in the FX graph, standard CPU operations for
    // the comparison. No proprietary binary, handle or reserve crosses IPC.
    private static nint SpatialReference(Frame f, nint torch, LibrarySchema schema, nint[] args, nint[] buffers)
    {
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var one = f.Tuple([f.Integer(1),f.Integer(1)]);
        var zero = f.Tuple([f.Integer(0),f.Integer(0)]);
        var size = f.Tuple([f.Integer(1),f.Integer(1),f.Integer(2),f.Integer(2)]);
        var none = f.Attr(f.Import("builtins"), "None");
        string name = schema.Name;
        nint result;
        switch (name)
        {
            case "cudnn_affine_grid_generator":
                result = f.Invoke(aten, "affine_grid_generator", args[0], size, f.Boolean(true));
                break;
            case "cudnn_affine_grid_generator_backward":
                result = f.Invoke(aten, "affine_grid_generator_backward", args[0], size, f.Boolean(true));
                break;
            case "cudnn_grid_sampler":
                result = f.Invoke(aten, "grid_sampler_2d", args[0], args[1], f.Integer(0), f.Integer(0), f.Boolean(true));
                break;
            case "cudnn_grid_sampler_backward":
                result = f.Invoke(aten, "grid_sampler_2d_backward", args[2], args[0], args[1], f.Integer(0),
                    f.Integer(0), f.Boolean(true), f.Tuple([f.Boolean(true),f.Boolean(true)]));
                break;
            case "convolution_backward_overrideable":
            case "mps_convolution_backward":
            case "mps_convolution_transpose_backward":
                int dy = name == "convolution_backward_overrideable" ? 0 : 1;
                bool transpose = name == "mps_convolution_transpose_backward";
                result = f.Invoke(aten, "convolution_backward", args[dy], args[1-dy], args[2],
                    f.Tuple([f.Integer(2)]),one,zero,one,f.Boolean(transpose),zero,f.Integer(2),
                    f.Tuple([f.Boolean(true),f.Boolean(true),f.Boolean(!transpose)]));
                if (transpose) result = f.Tuple([f.Item(result,0), f.Item(result,1)]);
                break;
            default:
                bool add = name.EndsWith("_add_relu", StringComparison.Ordinal);
                bool inverse = name.EndsWith("_transpose", StringComparison.Ordinal);
                var bias = schema.Inputs.Any(p => p.Name == "bias") ? args[^1] : none;
                result = f.Invoke(aten, "convolution",args[0],args[1],bias,one,zero,one,f.Boolean(inverse),zero,f.Integer(2));
                if (add)
                {
                    var half = f.Invoke(f.Import("builtins"), "float", f.String("0.5"));
                    result = f.Invoke(aten, "add", result, f.Invoke(aten, "mul", args[2], half));
                }
                if (name.EndsWith("_relu", StringComparison.Ordinal)) result = f.Invoke(aten, "relu",result);
                break;
        }
        Console.Error.WriteLine($"Reference {name}.{schema.Overload}: composed CPU PyTorch spatial kernel.");
        for (int i = 0; i < buffers.Length; ++i)
            f.Invoke(buffers[i], "copy_", buffers.Length == 1 ? result : f.Item(result, i));
        return result;
    }
}
