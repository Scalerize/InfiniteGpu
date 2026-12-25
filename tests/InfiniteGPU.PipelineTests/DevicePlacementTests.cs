using InfiniteGPU.Compute.Planning;

internal static class DevicePlacementTests
{
    internal static void Run()
    {
        static PipelineDevice Device(long memory, long disk) => new(Guid.NewGuid(), memory, disk, 8, 40, 4, false);
        static PipelineLayout Layout(BlockFootprint[] costs) =>
            new(new(PipelineFamily.Encoder, costs.Length - 2, 1, 1, 1, 1), costs, default, 0);
        static void Require(bool expected)
        {
            if (!expected) throw new InvalidOperationException("Bad device placement.");
        }

        // Two equal halves would both be sent to the larger provider.
        var even = Layout(Enumerable.Repeat(new BlockFootprint(25, 30), 8).ToArray());
        var large = Device(150, 500);
        var small = Device(50, 500);
        var pair = new DevicePlanner(even, 0, new long[8], [large, small], 0, 0).Plan(0, 0, 8, 1);
        Require(pair.Length == 2 && pair.Select(s => s.PreferredDevice).Distinct().Count() == 2);
        Require(pair.Single(s => s.PreferredDevice == large.Id).Stage.Range.Count == 6);
        Require(pair.Single(s => s.PreferredDevice == small.Id).Stage.Range.Count == 2);
        // Disk and RAM from two machines cannot be combined into one budget.
        var constrained = new DevicePlanner(even, 0, new long[8], [Device(10000, 70), small], 5, 5);
        var parts = constrained.Plan(0, 1, 8, 1);
        Require(parts.Length == 4 && parts.All(p => p.Stage.Range.Count == 2));
        // Reserve headroom for every device that can run a parallel branch.
        var branches = new DevicePlanner(even, 0, new long[8], [Device(500, 300), large], 0, 0).Plan(0, 3, 8, 2);
        Require(branches[1].Stage.Range.Count == 6 && branches[1].MemoryLimit == 150);
        var queue = new DevicePlanner(even, 0, new long[8], [], 0, 0).Plan(0, 0, 8, 1);
        Require(queue.All(s => s.PreferredDevice == null && s.Stage.MemoryBytes == 25));
        Require(constrained.ScratchCapacity(0, 0) == 9975 && constrained.ScratchCapacity(1, 200) == 175);
        var decoder = new PipelineNetwork(PipelineFamily.Vits, 1, 1, 1, 1, 1, Vocoder: new(6, 32, 7));
        const int frame = (8 + 2 * 7) * 32 * sizeof(float);
        Require(PipelinePlanner.FrameTile(decoder, 500, frame * 144) == 132);
        Require(PipelinePlanner.FrameTile(decoder, 64, frame * 144) == 64);
        Require(PipelinePlanner.FrameTile(decoder, 64, frame) == 1);
        var margin = even.WithAllocationMargin(20);
        Require(margin.Blocks[0] == new BlockFootprint(30, 30) && even.Blocks[0].Resident == 25);
        int trials = 0;
        var random = new Random(971);
        for (int length = 2; length <= 10; length++)
        for (int run = 0; run < 150; run++)
        {
            var costs = Enumerable.Range(0, length).Select(_ => new BlockFootprint(random.Next(1, 30), random.Next(1, 70))).ToArray();
            var scratch = Enumerable.Range(0, length).Select(_ => (long)random.Next(30)).ToArray();
            var offers = Enumerable.Range(0, random.Next(1, 5)).Select(_ => Device(random.Next(20, 140), random.Next(50, 220))).ToArray();
            var planner = new DevicePlanner(Layout(costs), 2, scratch, offers, 7, 11);
            int min = Minimum(0);
            try
            {
                var plan = planner.Plan(0, 0, length, 1);
                Require(plan.Length == min);
                int start = 0;
                foreach (var item in plan)
                {
                    var assigned = offers.Single(d => d.Id == item.PreferredDevice);
                    var stage = item.Stage;
                    Require(stage.Range.Start == start && stage.Range.Count > 0);
                    var interval = costs[start..stage.Range.End];
                    Require(stage.MemoryBytes == 2 + interval.Sum(p => p.Resident) + scratch[start..stage.Range.End].Max());
                    Require(stage.DownloadBytes == interval.Sum(p => p.Transfer));
                    Require(stage.MemoryBytes <= assigned.MemoryBytes &&
                        stage.DownloadBytes + 7 + (start == 0 ? 11 : 0) <= assigned.DiskBytes);
                    start = stage.Range.End;
                }
                Require(start == length);
            }
            catch (StageCapacityException failure)
            {
                Require(min > length && failure.Stage.Range.Count == 1);
            }
            trials++;

            int Minimum(int from)
            {
                if (from == length) return 0;
                int minimum = length + 1;
                long ram = 2, disk = from == 0 ? 18 : 7, temp = 0;
                for (int i = from; i < length; ++i)
                {
                    ram += costs[i].Resident;
                    disk += costs[i].Transfer;
                    temp = Math.Max(temp, scratch[i]);
                    if (!offers.Any(d => d.MemoryBytes >= ram + temp && d.DiskBytes >= disk)) break;
                    minimum = Math.Min(minimum, 1 + Minimum(i + 1));
                }
                return minimum;
            }
        }
        Console.WriteLine($"PASS {trials} exhaustive heterogeneous memory, disk, scratch and worker eligibility checks.");
    }
}
