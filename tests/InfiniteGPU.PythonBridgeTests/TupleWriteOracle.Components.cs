using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int ComponentCalls = 7;
    internal const int ComponentWrites = 3;

    internal static bool IsComponent(LibrarySchema schema) =>
        schema.Name is "frexp" or "mode" || schema.Name == "repeat_interleave" && schema.Overload != "self_int";

    private static Sample ComponentCase(LibrarySchema schema)
    {
        if (schema.Name == "mode")
            return new([F([3,5], 5,2,2,5,0, 3,-4,-1,0,8, -9,-9,3,-9,6)],
                new(new AtenInteger("dim", -1), new AtenFlag("keepdim", true)),
                [F([3,1], 2,-4,-9), I([3,1], 2,1,3)]);
        if (schema.Name == "frexp")
        {
            float p = MathF.ScaleB(1f, 104);
            int special = OperatingSystem.IsWindows() ? -1 : 0;
            int[] exponents = [0,0,1,-1,special,special,special,105,6,0];
            return new([F([2,5], 0,-0f,1,-.25f,float.PositiveInfinity,float.NegativeInfinity,float.NaN,p,-35,.75f)],
                new(), [F([2,5], 0,-0f,.5f,-.5f,float.PositiveInfinity,float.NegativeInfinity,float.NaN,.5f,-35f/64,.75f),
                    new(FxElementType.Int32, [2,5], MemoryMarshal.AsBytes(exponents.AsSpan()).ToArray())]);
        }
        var counts = I([4], 0,3,1,2);
        var length = new AtenInteger("output_size", 6);
        if (schema.Overload != "self_Tensor") return new([counts], new(length), [I([6], 1,1,1,2,3,3)]);
        return new([F([2,4,2], 1,2, 3,4, 5,6, 7,8, 11,12, 13,14, 15,16, 17,18), counts],
            new(new AtenInteger("dim", -2), length),
            [F([2,6,2], 3,4,3,4,3,4,5,6,7,8,7,8, 13,14,13,14,13,14,15,16,17,18,17,18)]);
    }
}
