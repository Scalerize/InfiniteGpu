using System.Diagnostics;
using System.Runtime.InteropServices;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed partial class RegionCorpusTests
{
    private sealed record Distribution(double P50, double P95, double P99)
    {
        internal static Distribution Measure(double[] sample)
        {
            Array.Sort(sample);
            double At(int percent) => sample[(sample.Length * percent + 99) / 100 - 1];
            return new(At(50), At(95), At(99));
        }
    }

    private readonly record struct Sample(double ElapsedMs, double CompilationMs, double ExecutionMs,
        long AllocatedBytes, long InputBytes, long OutputBytes);

    private sealed record Measurement(string Policy, double CalibrationMs, RegionMeasurement[] Probes,
        Sample Cold, RegionAttempt[] FirstRoute, RegionAttempt[] LastRoute, Distribution ElapsedMs,
        Distribution CompilationMs, Distribution ExecutionMs, Distribution AllocatedBytes,
        long InputBytes, long OutputBytes, double PerSecond, long CacheHits, int CachedPrograms);

    private sealed class Trial : IDisposable
    {
        private readonly Workload workload;
        private readonly ExecutionPolicy policy;
        private readonly OrtRegionSession[] devices;
        private readonly RegionPlanner planner;
        private readonly RegionMeasurement[] probes;
        private readonly double calibrationMs;
        private readonly Sample[] samples;
        private Sample cold;
        private RegionAttempt[] firstRoute = [];
        private RegionAttempt[] lastRoute = [];

        internal Trial(Workload workload, OrtRegionBackend[] engines, ExecutionPolicy policy, int count, int scheduledExecutions)
        {
            this.workload = workload;
            this.policy = policy;
            samples = new Sample[count];
            devices = engines.Where(e => !policy.Required.HasValue || policy.Required == e.Target.Processor)
                .Select(e => new OrtRegionSession(e, 8, 32 << 20)).ToArray();
            try
            {
                long started = Stopwatch.GetTimestamp();
                var calibration = RegionCalibration.Measure(devices.Select(d => new RegionHardware(d, 64 << 20)),
                    policy, default, workload.Program, scheduledExecutions);
                planner = calibration.CreatePlanner();
                calibrationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                probes = [.. calibration.Measurements];
                foreach (var device in devices) device.Trim();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        internal void Run(int iteration)
        {
            long baseline = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            var result = planner.Execute(workload.Program, workload.Inputs, policy, default);
            double duration = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - baseline;
            Assert.Equal(workload.Expected.Length, result.Tensors.Length);
            for (int i = 0; i < result.Tensors.Length; i++)
            {
                if (!MemoryMarshal.Cast<byte, float>(workload.Expected[i])
                        .SequenceEqual(MemoryMarshal.Cast<byte, float>(result.Tensors[i])))
                    throw new InvalidDataException($"Numerical mismatch in {workload.Name}, output {i}.");
            }

            long compilation = 0, execution = 0, input = 0, output = 0;
            int steps = 0;
            foreach (var attempt in result.Attempts)
            {
                compilation += attempt.Compilation.Ticks;
                if (attempt.Outcome != RegionOutcome.Executed) continue;
                if (attempt.Planned != attempt.Observed || attempt.Observed.Processor == Processor.Unverified ||
                    policy.Required.HasValue && attempt.Observed.Processor != policy.Required)
                    throw new InvalidDataException("Execution provider mismatch.");
                execution += attempt.Execution.Ticks;
                steps += attempt.StepCount;
                input += attempt.InputBytes;
                output += attempt.OutputBytes;
            }
            Assert.Equal(workload.Program.Steps.Length, steps);
            var sample = new Sample(duration, TimeSpan.FromTicks(compilation).TotalMilliseconds,
                TimeSpan.FromTicks(execution).TotalMilliseconds, allocated, input, output);
            if (iteration == -1)
            {
                cold = sample;
                firstRoute = [.. result.Attempts];
            }
            if (iteration < 0) return;
            samples[iteration] = sample;
            if (iteration == samples.Length - 1) lastRoute = [.. result.Attempts];
        }

        internal Measurement Report()
        {
            var elapsed = Distribution.Measure(samples.Select(s => s.ElapsedMs).ToArray());
            Assert.All(devices, d => Assert.InRange(d.CachedPrograms, 0, 8));
            return new(policy.Required?.ToString() ?? "Auto", calibrationMs, probes, cold, firstRoute, lastRoute,
                elapsed, Distribution.Measure(samples.Select(s => s.CompilationMs).ToArray()),
                Distribution.Measure(samples.Select(s => s.ExecutionMs).ToArray()),
                Distribution.Measure(samples.Select(s => (double)s.AllocatedBytes).ToArray()),
                samples.Sum(s => s.InputBytes), samples.Sum(s => s.OutputBytes),
                samples.Length * 1000 / samples.Sum(s => s.ElapsedMs),
                devices.Sum(d => d.CacheHits), devices.Sum(d => d.CachedPrograms));
        }

        public void Dispose()
        {
            foreach (var device in devices) device.Dispose();
        }
    }
}
