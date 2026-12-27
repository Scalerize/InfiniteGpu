using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Pipelines.Diffusion;
using static TorchSharp.torch;

internal static partial class DenoisingChecks
{
    private static void NoiseTrajectories()
    {
        using var resource = typeof(DenoisingChecks).Assembly.GetManifestResourceStream("NoiseReference.json")!;
        using var reference = JsonDocument.Parse(resource);
        int examples = 0;
        double max = 0;
        foreach (var row in reference.RootElement.EnumerateArray())
        {
            using var scope = NewDisposeScope();
            var sampler = ComponentCheckpoint.Read<NoiseSchedule>(row.GetProperty("config"));
            var expected = row.GetProperty("final").Deserialize<float[]>()!;
            var times = row.GetProperty("times").Deserialize<double[]>()!;
            using var seed = tensor(new[] { -1.25f, .375f, .75f, 2.0625f });
            int calls = 0;
            var output = sampler.Solve(seed, null, 0, 7, (sample, time) =>
            {
                if (calls >= times.Length || Math.Abs(time - times[calls]) > .0005)
                    throw new InvalidDataException($"Noise schedule {examples} differs at evaluation {calls}, t={time:G7}.");
                calls++;
                return sample * .31 + time * .002 - .12;
            });
            var values = output.data<float>().ToArray();
            if (calls != times.Length || values.Length != expected.Length)
                throw new InvalidDataException($"Invalid number of noise evaluations in case {examples}.");
            double error = values.Zip(expected, (a, b) => Math.Abs(a - b)).Max();
            if (!(error <= 5e-5)) throw new InvalidDataException($"Noise schedule {examples} [{sampler.Scheduler}] differs by {error:E4}.");
            max = Math.Max(error, max);
            examples++;
        }
        if (examples < 10) throw new InvalidDataException("Missing solver trajectories.");
        Console.WriteLine($"PASS {examples} DDIM, Euler and PLMS trajectories vs Diffusers, maximum error {max:E4}.");
    }
}
