using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Mobile.Diagnostics;
using InfiniteGPU.Mobile.Diagnostics.Vulkan;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Region = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.Mobile.Bridge;

internal sealed record PhoneMeasurement(string Kind, string Provider, string Device, bool Verified,
    double? MedianMs, bool Selected);

/// <summary>Local evidence on one fixed shape. Never a claim about a different shape, driver or remote lease.</summary>
internal sealed class PhoneAccelerators(Func<bool> allowed)
{
    internal sealed record Candidate(IRegionBackend Backend, string Device);
    private sealed record Observation(Candidate Device, TimeSpan[] Times)
    {
        internal bool Verified => Times.Length == Trials;
        internal TimeSpan Median => Times[Trials / 2];

        internal PhoneMeasurement Describe(ExecutionTarget? selection)
        {
            var target = Device.Backend.Target;
            string kind = target.Processor switch
            {
                Processor.Cpu => "CPU", Processor.Gpu => "GPU", Processor.Npu => "NPU", _ => "Accelerator"
            };
            return new(kind, target.Provider, Device.Device, Verified,
                Verified ? Median.TotalMilliseconds : null, selection == target);
        }
    }

    private const int Trials = 3;
    private static readonly Region Graph = new([new(ScalarType.Float32, [1, 1, 3, 3]),
        new(ScalarType.Float32, [1, 1, 2, 2])], [new(new Convolution(2, 1, false, [], [], []), [0, 1])], [2], 4096);

    internal PhoneMeasurement[] Discover(string? verifiedRenderer, CancellationToken ct,
        IEnumerable<IRegionBackend>? additional = null, Action<PhoneMeasurement[]>? progress = null)
    {
        Check(ct);
        var candidates = new List<Candidate> { new(OrtRegionBackend.Cpu(1), "CPU") };
        if (verifiedRenderer != null)
            candidates.Add(new(PhoneConvolution.Vulkan(verifiedRenderer, allowed), verifiedRenderer));
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            try
            {
                var devices = NnapiConvolution.Discover();
                for (int i = 0; i < devices.Count && candidates.Count < 14; i++)
                {
                    var device = devices[i];
                    candidates.Add(new(PhoneConvolution.Nnapi(device, i, allowed),
                        $"{device.Name} · v{device.Version} · niveau {device.FeatureLevel}"));
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or
                InvalidOperationException or InvalidDataException)
            {
                // NNAPI is an optional system API. Retain the independently verified paths.
            }
        }
        if (additional != null)
        {
            foreach (var backend in additional.Take(16 - candidates.Count))
                if (!candidates.Any(c => c.Backend.Target == backend.Target))
                    candidates.Add(new(backend, backend.Target.Provider));
        }
        return Measure(candidates, ct, progress);
    }

    internal PhoneMeasurement[] Measure(IReadOnlyList<Candidate> devices, CancellationToken ct,
        Action<PhoneMeasurement[]>? progress = null)
    {
        if (devices.Count is < 1 or > 16 || devices[0].Backend.Target.Processor != Processor.Cpu)
            throw new ArgumentException("Expected a CPU reference followed by local devices.");
        var measurements = new List<Observation>(devices.Count);
        foreach (var device in devices)
        {
            var observation = Observe(device, ct);
            Check(ct);
            measurements.Add(observation);
            // Until the separate planner run succeeds, no device has been selected.
            progress?.Invoke([.. measurements.Select(m => m.Describe(null))]);
        }
        ExecutionTarget? choice = null;
        if (measurements[0].Verified)
        {
            Check(ct);
            var qualified = measurements.Where(m => m.Verified &&
                m.Device.Backend.Target.Processor is Processor.Cpu or Processor.Gpu or Processor.Npu);
            var planner = new RegionPlanner(qualified.Select(m =>
                new RegionDevice(m.Device.Backend, GpuProbeBudget.AllocationLimit,
                    graph => allowed() && PhoneConvolution.Matches(graph)
                        ? new RegionCost(m.Median.Ticks, 0, 0, 0, 0, 0) : null)));
            try
            {
                var result = planner.Execute(Graph, Data(0), new(null, true), ct);
                if (Correct(result, 0) && result.ObservedTarget == result.Target) choice = result.Target;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A failed execution does not authorize replay or the use of a different backend.
            }
        }
        Check(ct);
        return [.. measurements.Select(m => m.Describe(choice))];
    }

    private Observation Observe(Candidate device, CancellationToken ct)
    {
        var times = new TimeSpan[Trials];
        var runtime = new RegionRuntime([device.Backend]);
        var target = device.Backend.Target;
        try
        {
            for (int i = 0; i < Trials; i++)
            {
                Check(ct);
                var result = runtime.Execute(Graph, Data(i), new(target.Processor, true), ct);
                if (result.Target != target || !Correct(result, i) ||
                    target.Processor != Processor.Unverified && result.ObservedTarget != target)
                    return new(device, []);
                times[i] = result.Elapsed;
            }
            Array.Sort(times);
            return new(device, times);
        }
        catch (Exception) when (!ct.IsCancellationRequested && allowed()) { return new(device, []); }
    }

    private static byte[][] Data(int pass)
    {
        float[] x = ConvolutionSample.Input, w = ConvolutionSample.Filter;
        if (pass == 1) Array.Reverse(x);
        if (pass == 2) w = [1, 0, 0, -1];
        return [MemoryMarshal.AsBytes(x.AsSpan()).ToArray(), MemoryMarshal.AsBytes(w.AsSpan()).ToArray()];
    }

    private static bool Correct(RegionResult result, int pass)
    {
        ReadOnlySpan<float> expected = pass switch
        {
            1 => [-11, -10, -8, -7],
            2 => [-4, -4, -4, -4],
            _ => ConvolutionSample.Expected
        };
        return result.Tensors is [{ Length: 16 }] &&
            MemoryMarshal.Cast<byte, float>(result.Tensors[0]).SequenceEqual(expected);
    }

    private void Check(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!allowed()) throw new OperationCanceledException();
    }
}
