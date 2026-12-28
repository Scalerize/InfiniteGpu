using System.Globalization;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Xunit;
using Xunit.Abstractions;

namespace InfiniteGPU.RuntimeTests;

/// <summary>Repeat an exact typed fixture on a selected and independently calibrated DirectML adapter.</summary>
internal static class StrictGpuOracle
{
    internal static void VerifyIfRequested(ITestOutputHelper log, TensorRegion region,
        IReadOnlyList<byte[]> inputs, IReadOnlyList<byte[]> expected)
    {
        if (!OperatingSystem.IsWindows() ||
            Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is not { } adapter) return;
        var gpu = OrtRegionBackend.DirectML(int.Parse(adapter, CultureInfo.InvariantCulture));
        var policy = new ExecutionPolicy(Processor.Gpu, true);
        var checks = RegionCalibration.Measure([new(gpu, 8 << 20)], policy, default, region);
        // A tuple may require different kernels for each projection. Match the
        // two probes of each profile to its own input and output geometry.
        var profiles = region.Steps.Select(step => ProbeKind.Of(region, step)).Distinct().ToArray();
        Assert.NotEmpty(profiles);
        Assert.Equal(2 * profiles.Length, checks.Measurements.Length);
        int index = 0;
        foreach (var profile in profiles)
        foreach (var side in new[] { 8, 128 })
        {
            var sample = new CalibrationProbe(profile, side).Program;
            var m = checks.Measurements[index++];
            Assert.Equal(gpu.Target, m.Target);
            Assert.Equal(profile.Operation, m.Operation);
            Assert.Equal(profile.Type, m.DataType);
            Assert.Equal(sample.Values.Take(sample.InputCount).Sum(t => (long)t.Bytes), m.InputBytes);
            var output = sample.Values[Assert.Single(sample.Outputs)];
            Assert.Equal(output.Type, m.OutputType);
            Assert.Equal((long)output.Bytes, m.OutputBytes);
            log.WriteLine("{0} · {1} → {2} bytes · {3}", m.Operation, m.InputBytes, m.OutputBytes, m.Status);
        }
        if (checks.Measurements.Any(m => !m.Supported)) return;
        var result = checks.CreatePlanner().Execute(region, inputs, policy, default);
        Assert.NotEmpty(result.Placements);
        Assert.All(result.Placements, p => Assert.Equal(gpu.Target, p.Target));
        Assert.Equal(gpu.Target, result.Target);
        Assert.Equal(expected.Count, result.Tensors.Length);
        long elements = 0;
        for (int i = 0; i < expected.Count; i++)
        {
            var spec = region.Values[region.Outputs[i]];
            Assert.Equal(spec.Bytes, expected[i].Length);
            Assert.Equal(expected[i], result.Tensors[i]);
            elements += spec.Dimensions.Aggregate(1L, (n, d) => n * d);
        }
        log.WriteLine("{0} · {1} exact values verified with a strict GPU reservation.",
            region.Steps[0].Operation.Kind, elements);
    }
}
