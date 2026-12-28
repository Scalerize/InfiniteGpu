using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static class CounterOracle
{
    internal const int Writes = 1;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var input = new FxTensor(FxElementType.Float32, [1, 1, 1, 4], new byte[16]);
        var executor = new FxRegionExecutor(runtime, default, 4096);
        static FxStep Clone(int slot) => new(FxOp.Aten, slot, Call: new("clone", "", [slot], new()));
        foreach (float p in new[] { 0f, .25f, .75f })
        {
            var attributes = new AtenArguments(new AtenNumber("dropout_p", p),
                new AtenInteger("seed", 0), new AtenInteger("offset", 0));
            FxStep fill = new(FxOp.Aten, 1, Call: new(schema.Name, "", [1], attributes));
            var source = new FxRegion(2, 1, [Clone(0), fill, Clone(2)], [3]);
            var actual = executor.Execute(source, [input], default).Single();
            float[] expected = [0x6627e8d5u, 0xe169c58du, 0xbc57ac4cu, 0x9b00dbd8u];
            for (int j = 0; j < expected.Length; j++) expected[j] /= 4294967296f;
            if (actual.Type != FxElementType.Float32 || !actual.Shape.SequenceEqual(input.Shape) ||
                !MemoryMarshal.Cast<byte, float>(actual.Data.AsSpan()).SequenceEqual(expected) ||
                input.Data.Any(b => b != 0)) throw new InvalidDataException("A counter uniform or its source changed.");
        }
    }
}
