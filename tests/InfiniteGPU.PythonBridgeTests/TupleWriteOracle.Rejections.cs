using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal static void RejectUnsafe()
    {
        int refused = 0;
        var source = AtenOperations.Resolve("max", "dim_max")!;
        var sample = Example(source);
        // Slot 0 is external. Slots 1,2 allocate float values and Int64 indices.
        // Slots 3,4 project the same write. Slots 5,6 copy the results.
        var region = sample.Plan(source);
        Reject(region, training: true);
        Reject(region with { Outputs = [1, 5, 6] });
        Reject(region with { Outputs = [3, 5, 6] });
        Reject(region with { Steps = region.Steps.Take(5).ToArray(), Outputs = [5] });
        Reject(Edit(1, args => args with { Arguments = new(new AtenIntegers("size", [2])) }));
        Reject(Edit(0, args => args with { Arguments = new(new AtenIntegers("size", [1])) }));
        Reject(Edit(3, args => args with { Output = 0 }));
        Reject(Edit(3, args => args with { Slots = [0, 2, 1] }));
        Reject(Edit(3, args => args with { Name = "min", Overload = "dim_min" }));
        Reject(Edit(3, args => args with { Arguments = new(new AtenInteger("dim", 0)) }));
        Reject(Edit(4, args => new("relu", "", args.Slots, new())));
        Reject(Destinations([0, 1, 1]));
        Reject(Destinations([0, 0, 2]));
        Reject(region with { Steps = [.. region.Steps, region.Steps[4] with
            { Input = 1, Call = region.Steps[4].Call! with { Slots = [1] } }], Outputs = [5, 6, 7] });

        source = AtenOperations.Resolve("_embedding_bag", "out")!;
        sample = Example(source);
        region = sample.Plan(source);
        _ = FxBinding.ForExecution(region, sample.Inputs, 4096, false, default);
        // The last two integer outputs have equal contents but must not share storage.
        // Aliasing one of the offsets is unsafe, even with a matching integer shape.
        Reject(Destinations([0, 1, 2, 3, 4, 5, 5]));
        Reject(Destinations([0, 1, 2, 3, 4, 5, 2]));
        Reject(Edit(7, args => args with { Output = 2 }));
        Reject(Edit(7, args => args with { Name = "_embedding_bag_forward_only" }));
        Reject(region with { Outputs = [6, .. region.Outputs] });
        Reject(region, training: true);
        Console.WriteLine($"PASS {refused} invalid tuple mutations refused, including training, destinations, aliases, sibling mismatches and observable writes.");

        FxRegion Edit(int index, Func<FxAtenCall, FxAtenCall> change)
        {
            var steps = region.Steps.ToArray();
            steps[index] = steps[index] with { Call = change(steps[index].Call!) };
            return region with { Steps = steps };
        }

        FxRegion Destinations(int[] slots)
        {
            var steps = region.Steps.ToArray();
            int ports = sample.Expected.Length;
            for (int i = ports; i < ports * 2; ++i)
                steps[i] = steps[i] with { Call = steps[i].Call! with { Slots = slots } };
            return region with { Steps = steps };
        }

        void Reject(FxRegion plan, bool training = false)
        {
            try { _ = FxBinding.ForExecution(plan, sample.Inputs, 4096, training, default); }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException) { ++refused; return; }
            throw new InvalidDataException("A private tuple guard was bypassed.");
        }
    }
}
