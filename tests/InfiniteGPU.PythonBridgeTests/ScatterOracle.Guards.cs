using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class ScatterOracle
{
    internal static void RejectUnsafe()
    {
        var source = AtenOperations.Resolve("scatter", "src")!;
        var sample = Sample(source, false);
        Reject(source, sample, index: -1);
        Reject(source, sample, index: 4);
        Reject(source, sample, index: 0); // Repeats an existing coordinate.
        Reject(source, sample with { Arguments = new(new AtenInteger("dim", 2)) });
        Reject(source, sample with { Inputs = [sample.Inputs[0], sample.Inputs[1], Float([], [1])] });
        var copied = AtenOperations.Resolve("index_copy", "")!;
        var whole = Sample(copied, false);
        Reject(copied, whole, index: -1);
        Reject(copied, whole, index: 0);
        Reject(copied, sample); // Element indices cannot address a whole slice.
        var add = AtenOperations.Resolve("index_add", "")!;
        Reject(add, whole with { Arguments = new(new AtenInteger("dim", -1), new AtenNumber("alpha", .5)) });
        var reduced = AtenOperations.Resolve("scatter_reduce", "two")!;
        Reject(reduced, sample with { Arguments = new(new AtenInteger("dim", -1), new AtenText("reduce", "mean")) });
        Reject(reduced, sample with { Arguments = new(new AtenInteger("dim", -1), new AtenText("reduce", "sum"),
            new AtenFlag("include_self", false)) });
        var write = AtenOperations.Resolve("scatter_", "src")!;
        Reject(write, sample, training: true);
        var explicitOutput = AtenOperations.Resolve("scatter", "src_out")!;
        var exposed = sample.Region(explicitOutput) with { Outputs = [3, 5] };
        Reject(explicitOutput, sample, region: exposed);

        static void Reject(LibrarySchema schema, TensorCase fixture, long? index = null,
            bool training = false, FxRegion? region = null)
        {
            var inputs = fixture.Inputs.ToArray();
            if (index.HasValue)
            {
                var bytes = inputs[1].Data.ToArray();
                MemoryMarshal.Cast<byte, long>(bytes)[0] = index.Value;
                inputs[1] = inputs[1] with { Data = bytes };
            }
            try { _ = FxBinding.ForExecution(region ?? fixture.Region(schema), inputs, 4096, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("An invalid scatter update was admitted.");
        }
    }
}
