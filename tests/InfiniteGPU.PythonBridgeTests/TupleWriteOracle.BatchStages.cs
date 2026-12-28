using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int BatchStageCalls = 14, StageWrites = 7;
    internal static bool IsBatchStage(LibrarySchema schema) => schema.Name is "batch_norm_stats" or
        "batch_norm_update_stats" or "batch_norm_elemt" or "batch_norm_gather_stats" or
        "batch_norm_gather_stats_with_counts" or "batch_norm_backward_reduce" or "batch_norm_backward_elemt";

    private static Sample StageSample(LibrarySchema schema)
    {
        var x = F([2,2], -1,1,1,3);
        var mean = F([2], 0,2);
        var inv = F([2], .5f,.5f);
        var weight = F([2], 2,4);
        var dy = F([2,2], 1,-1,3,7);
        var sum = F([2], 4,6);
        var dot = F([2], 2,8);
        var rate = new AtenNumber("momentum", .5);
        var eps = new AtenNumber("eps", 3);
        var counts = new FxTensor(FxElementType.Int32, [2], MemoryMarshal.AsBytes(new int[] {1,1}.AsSpan()).ToArray());
        return schema.Name switch
        {
            "batch_norm_stats" => new([x], new(eps), [mean,inv]),
            "batch_norm_update_stats" => new([x], new(rate), [mean,F([2],1,1)]),
            "batch_norm_elemt" => new([x,weight,F([2],-2,1),mean,inv], new(eps), [F([2,2], -3,-1,-1,3)]),
            "batch_norm_gather_stats" => new([x,F([2,2],0,2,0,2),F([2,2],.5f,.25f,.5f,.25f)],
                new(rate,eps,new AtenInteger("count",2)), [mean,F([2],.5f,.25f)]),
            "batch_norm_gather_stats_with_counts" => new([x,F([2,2],-3,1,1,5),F([2,2],1,1,1,1),F([2],1,3)],
                new(rate,new AtenNumber("eps", .5)), [F([2],0,4),inv]),
            "batch_norm_backward_reduce" => new([dy,x,mean,inv,weight],
                new(new AtenFlag("input_g",true),new AtenFlag("weight_g",true),new AtenFlag("bias_g",true)),
                [sum,dot,F([2],1,4),sum]),
            "batch_norm_backward_elemt" => new([dy,x,mean,inv,weight,sum,dot,counts],
                new(), [F([2,2],-.75f,-6,.75f,6)]),
            _ => throw new InvalidDataException("Unknown batch normalization stage.")
        };
    }

    private static nint StageReference(Frame f, nint torch, LibrarySchema schema, nint[] x, nint[] buffers)
    {
        nint Add(nint a, nint b) => f.Invoke(torch, "add", a, b);
        nint Sub(nint a, nint b) => f.Invoke(torch, "sub", a, b);
        nint Mul(nint a, nint b) => f.Invoke(torch, "mul", a, b);
        nint Sum(nint a) => f.Invoke(torch, "sum", a, f.Integer(0));
        nint Mean(nint a) => f.Invoke(torch, "mean", a, f.Integer(0));
        nint Square(nint a) => f.Invoke(torch, "square", a);
        nint[] expected;
        switch (schema.Name)
        {
            case "batch_norm_stats":
                var average = Mean(x[0]);
                expected = [average, f.Invoke(torch, "rsqrt", Add(Mean(Square(Sub(x[0], average))), f.Integer(3)))];
                break;
            case "batch_norm_elemt":
                expected = [Add(Mul(Mul(Sub(x[0],x[3]),x[4]),x[1]),x[2])];
                break;
            case "batch_norm_gather_stats":
            case "batch_norm_gather_stats_with_counts":
                // Second moment identity is independent of the centered implementation.
                var weights = x.Length == 4 ? f.Invoke(x[3], "unsqueeze", f.Integer(1)) : 0;
                nint Average(nint a) => weights == 0 ? Mean(a) :
                    f.Invoke(torch, "div", Sum(Mul(a, weights)), Sum(weights));
                var center = Average(x[1]);
                var second = Add(Square(x[1]), f.Invoke(torch, "reciprocal", Square(x[2])));
                expected = [center, f.Invoke(torch, "rsqrt", Sub(Average(second), Square(center)))];
                break;
            case "batch_norm_backward_reduce":
                var sum = Sum(x[0]);
                var dot = Sum(Mul(x[0], Sub(x[1],x[2])));
                expected = [sum,dot,Mul(dot,x[3]),sum];
                break;
            case "batch_norm_backward_elemt":
                var none = f.Attr(f.Import("builtins"), "None");
                var gradients = f.Invoke(f.Attr(f.Attr(torch, "ops"), "aten"), "native_batch_norm_backward",
                    x[0],x[1],x[4],none,none,x[2],x[3],f.Boolean(true),f.Integer(3),
                    f.Tuple([f.Boolean(true),f.Boolean(true),f.Boolean(true)]));
                expected = [f.Item(gradients, 0)];
                break;
            default: throw new InvalidDataException("Unknown stage reference.");
        }
        for (int i = 0; i < buffers.Length; ++i) f.Invoke(buffers[i], "copy_", expected[i]);
        Console.Error.WriteLine($"REFERENCE {schema.Signature} via CPU PyTorch composition (direct kernel requires CUDA).");
        return expected.Length == 1 ? expected[0] : f.Tuple(expected);
    }
}
