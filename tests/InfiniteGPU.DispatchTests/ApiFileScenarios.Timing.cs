#if DISPATCH_REAL_PIPELINES
using System.Text.Json;

namespace InfiniteGPU.DispatchTests;

internal sealed partial class DispatchScenarios
{
    private sealed partial class FileScenarios
    {
        private sealed record StageTiming(int Provider, int Index)
        {
            internal double Launch { get; set; }
            internal double Staging { get; set; }
            internal double ReadInputs { get; set; }
            internal double Ipc { get; set; }
            internal double Publishing { get; set; }
            internal long ActivationBytes { get; set; }
            internal long CheckpointBytes { get; set; }
        }

        private sealed record Trial(double Elapsed, double Waiting, IReadOnlyList<CompletedStage> Jobs);
        private sealed record TrialResult(string Hash, byte[]? Bytes, JsonElement? Value, Trial Timing);

        private static void CompareOutputs(string name, TrialResult reference, TrialResult distributed)
        {
            if (reference.Hash == distributed.Hash)
            {
                Console.WriteLine($"PASS {name} identical result with full and partial checkpoints through isolated workers.");
                return;
            }

            // Float32 kernels may reduce in different orders across shapes and thread counts.
            // Compare only the score fields of ranked predictions, retaining every class and its order.
            if (reference.Value is not { ValueKind: JsonValueKind.Array } first ||
                distributed.Value is not { ValueKind: JsonValueKind.Array } second ||
                first.GetArrayLength() == 0 || first.GetArrayLength() != second.GetArrayLength())
                throw new InvalidDataException($"Output mismatch for {name}.");
            double error = 0;
            for (int i = 0; i < first.GetArrayLength(); i++)
            {
                Require(first[i].EnumerateObject().Count() == 2 && second[i].EnumerateObject().Count() == 2);
                Require(first[i].GetProperty("label").GetString() == second[i].GetProperty("label").GetString());
                error = Math.Max(error, Math.Abs(first[i].GetProperty("score").GetDouble() -
                    second[i].GetProperty("score").GetDouble()));
            }
            Console.WriteLine($"Compared {name} ranked scores, maximum absolute difference {error:G8}.");
            Require(error <= 1e-5);
        }

        private static void ReportTrials(string name, List<Trial> baseline, List<Trial> split)
        {
            double single = Summary("single", baseline);
            double many = Summary("distributed", split);
            Console.WriteLine(FormattableString.Invariant($"BENCH {name} speedup {single / many:F3}x"));

            double Summary(string mode, List<Trial> trials)
            {
                double Median(Func<Trial, double> metric)
                {
                    var values = trials.Select(metric).Order().ToArray();
                    return (values[(values.Length - 1) / 2] + values[values.Length / 2]) * .5;
                }

                double elapsed = Median(t => t.Elapsed);
                double active = Median(t => t.Jobs.Sum(j => j.Response.Metrics.ComputeSeconds));
                double critical = Median(t => t.Jobs.GroupBy(j => j.Timing.Index).Sum(g => g.Max(j => j.Response.Metrics.ComputeSeconds)));
                double overhead = Median(t => t.Jobs.Sum(j => j.Timing.Ipc + j.Timing.Launch));
                double weights = Median(t => t.Jobs.Sum(j => j.Timing.Staging));
                double transfer = Median(t => t.Jobs.Sum(j => j.Timing.Publishing + j.Timing.ReadInputs));
                double waiting = Median(t => t.Waiting);
                long peak = trials.Max(t => t.Jobs.Max(j => j.Response.PeakBytes));
                var stages = trials[0].Jobs.Select(j =>
                    $"{j.Timing.Index}@{j.Timing.Provider}({j.Timing.CheckpointBytes}/{j.Timing.ActivationBytes})");
                Console.WriteLine(FormattableString.Invariant(
                    $"BENCH {name} {mode} n={trials.Count} wall={elapsed:F4} waiting={waiting:F4} worker-sum={active:F4} worker-critical={critical:F4} sandbox-and-ipc-sum={overhead:F4} staging-sum={weights:F4} network-and-submit-sum={transfer:F4} max-MiB={peak >> 20} stage@provider(checkpoint/activation-bytes)={string.Join(",", stages)}"));
                return elapsed;
            }
        }
    }
}
#endif
