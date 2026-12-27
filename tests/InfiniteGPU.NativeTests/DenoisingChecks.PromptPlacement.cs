using InfiniteGPU.Compute.Planning;

internal static partial class DenoisingChecks
{
    private static void CheckProjectedPlacement(PipelineLayout source)
    {
        // Hold one layer's temporary buffers live, so no complete first block
        // fits. Disable the separate disk-streaming fallback in this unit case.
        var layout = source with { Projections = [] };
        int heads = layout.TensorUnits(1, true), neurons = layout.TensorUnits(1, false);
        long minimum = Math.Max(One(true, heads), One(false, neurons));
        long ram = layout.MetadataBytes + layout.Shared.Resident + layout.Blocks.Sum(b => b.Resident) + MiB;
        var scratch = new long[layout.Blocks.Length];
        scratch[1] = ram - layout.MetadataBytes - minimum;
        var a = new PipelineDevice(Guid.NewGuid(), ram, long.MaxValue, 20, 200, 1, true) { SupportsTensorSections = true };
        var b = a with { Id = Guid.NewGuid() };
        var first = Plan([a, b]);
        var resumed = Plan([a]);
        if (!first.Stages.Select(p => p.Stage.Range).SequenceEqual(resumed.Stages.Select(p => p.Stage.Range)) ||
            resumed.Stages.Any(p => p.Stage.MemoryBytes > ram || p.PreferredDevice != a.Id) ||
            resumed.Stages.Count(p => p.Stage.Range.Section is { Attention: true }) < 2 ||
            resumed.Stages.Count(p => p.Stage.Range.Section is { Attention: false }) < 2)
            throw new InvalidDataException("Unable to resume the same prompt slices with one available PC.");
        foreach (var lease in resumed.Stages)
        {
            var stage = lease.Stage;
            if (stage.Range.Section is not { } part) continue;
            var price = layout.TensorBytes(stage.Range.Start, part);
            if (stage.DownloadBytes != layout.MetadataBytes + price.Transfer ||
                stage.MemoryBytes != layout.MetadataBytes + price.Resident + scratch[stage.Range.Start])
                throw new InvalidDataException("Missing video projection weight or workspace reservation.");
        }
        Reject(() => Plan([a with { SupportsTensorSections = false }]));
        Reject(() => Plan([a], maximumTransfer: 1500));

        long One(bool attention, int total)
        {
            int count = layout.TensorStep(1, attention);
            return layout.TensorBytes(1, new(attention, total - count, count, total)).Resident;
        }

        TiledPlan Plan(PipelineDevice[] devices, long maximumTransfer = long.MaxValue) =>
            new DevicePlanner(layout, 0, scratch, devices, 0, 0).PlanWithTiles(0, 0, 512, 1, new(12, 32, 1),
                _ => scratch, _ => 1024, maximumTransfer: maximumTransfer);

        static void Reject(Action operation)
        {
            try { operation(); }
            catch (InvalidOperationException) { return; }
            throw new InvalidDataException("A planner ignored a transfer or worker protocol limit.");
        }
    }
}
