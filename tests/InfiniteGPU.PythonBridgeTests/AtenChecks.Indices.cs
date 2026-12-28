using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class AtenChecks
{
    private static void ExerciseIndexReduction(IRegionExecutor executor, LibrarySchema schema)
    {
        bool maximum = schema.Name == "argmax";
        float[] numbers = [2, 8, 8, 1, 1, 9];
        var source = new FxTensor(FxElementType.Float32, [2, 3], MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
        var step = new FxStep(FxOp.Aten, 0, Call: new(schema.Name, schema.Overload,
            schema.WritesState ? [0, 1] : [0], new(new AtenInteger("dim", -1))));
        var region = schema.WritesState
            ? new FxRegion(0, 1, [Index(maximum ? "argmin" : "argmax", 0), step, Clone(2)], [3])
            : new FxRegion(0, 1, [step], [1]);
        var binding = FxBinding.ForExecution(region, [source], 4096, false, default);
        if (binding.Program.Steps.Length != (schema.WritesState ? 2 : 1) ||
            !ReferenceEquals(binding.Program.Steps[0].Contract?.Schema, schema) ||
            binding.Program.Steps[0].Operation is not IndexReduction { PreferNaN: true, SelectLast: false } ||
            binding.Program.Steps[0].SourceIndex != (schema.WritesState ? 1 : 0))
            throw new InvalidDataException("A reduction lost its source identity or retained a dead destination.");
        var result = new FxRegionExecutor(executor, default, 4096).Execute(region, [source], default).Single();
        long[] indices = maximum ? [1, 2] : [0, 0];
        if (result.Type != FxElementType.Int64 || result.Shape is not [2] ||
            !MemoryMarshal.Cast<byte, long>(result.Data).SequenceEqual(indices))
            throw new InvalidDataException("Incorrect Int64 reduction or tie order.");
        Reject(() => binding.ValidateOutputs([new(FxElementType.Float32, [2], new byte[8])]));
        Reject(() => binding.ValidateOutputs([result with { Shape = [2, 1] }]));
        foreach (long invalid in new long[] { -1, 3, 1L << 32 })
            Reject(() => binding.ValidateOutputs([result with { Data = [.. BitConverter.GetBytes(invalid), .. BitConverter.GetBytes(0L)] }]));

        static void Reject(Action action)
        {
            try { action(); }
            catch (InvalidDataException) { return; }
            throw new InvalidDataException("An invalid reduction reply was accepted.");
        }
    }

    private static FxStep Index(string name, int slot, int axis = 1, int? destination = null)
        => new(FxOp.Aten, slot, Call: new(name, destination.HasValue ? "out" : "",
            destination.HasValue ? [slot, destination.Value] : [slot], new(new AtenInteger("dim", axis))));

    private static void RejectInvalidIndexReductions()
    {
        var x = new FxTensor(FxElementType.Float32, [2, 3], new byte[24]);
        var indices = new FxTensor(FxElementType.Int64, [2], new byte[16]);
        var old = Index("argmax", 0);
        var write = Index("argmin", 0, destination: 1);
        var good = new FxRegion(0, 1, [old, write, Clone(2)], [3]);
        Reject(good, [x], true);
        Reject(new(0, 1, [old], [1]), [x], true);
        Reject(new(0, 1, [Index("argmax", 0, axis: 2)], [1]), [x]);
        Reject(new(0, 2, [write, Clone(2)], [3]), [x, indices]);
        Reject(new(0, 2, [Index("argmax", 1), Index("argmin", 0, destination: 2), Clone(3)], [4]), [x, x]);
        Reject(good with { Steps = [Index("argmax", 0, axis: 0), write, Clone(2)] }, [x]);
        Reject(good with { Steps = [Clone(0), write, Clone(2)] }, [x]);
        Reject(good with { Outputs = [1, 3] }, [x]);
        Reject(good with { Outputs = [2, 3] }, [x]);
        Reject(good with { Steps = [old, write, Clone(2), Clone(1)], Outputs = [3, 4] }, [x]);
        Reject(good with { Steps = [old, write, Clone(2), Clone(2)], Outputs = [3, 4] }, [x]);
        Reject(new(0, 1, [old, write], [2]), [x]);
        // Check the eight-byte result budget without allocating a large user input.
        var large = new FxStep(FxOp.Aten, 0, Call: new("expand", "", [0],
            new(new AtenIntegers("size", [4097, 1024, 1]))));
        var wide = new FxRegion(0, 1, [large, Index("argmin", 1, axis: -1)], [2]);
        var scalar = new FxTensor(FxElementType.Float32, [1, 1, 1], new byte[4]);
        var layout = new FxBinding(wide, [scalar], 1L << 30, default);
        if (layout.Program.Values[^1].Bytes <= FxTensor.MaximumBytes) throw new InvalidDataException("Invalid large index fixture.");
        Reject(wide, [scalar]);

        static void Reject(FxRegion region, FxTensor[] inputs, bool training = false)
        {
            try { _ = FxBinding.ForExecution(region, inputs, 1L << 30, training, default); }
            catch (Exception e) when (e is NotSupportedException or InvalidDataException) { return; }
            throw new InvalidDataException("An unsafe FX index reduction was admitted.");
        }
    }
}
