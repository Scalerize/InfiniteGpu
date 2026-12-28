using System.Runtime.InteropServices;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.LiteRT;

namespace InfiniteGPU.LiteRTTests;

internal static class NativeChecks
{
    internal static void Calibrate(Fixture matrix)
    {
        var cpu = new LiteRtRegionBackend(Processor.Cpu, () => true);
        var calibration = RegionCalibration.Measure([new RegionHardware(cpu, 64L << 20)], default, default);
        var measurements = calibration.Measurements;
        var invalid = measurements.Where(m => m.Status is not (ProbeStatus.Verified or ProbeStatus.Unavailable)).ToArray();
        foreach (var m in invalid) Console.Error.WriteLine($"Rejected sample {m.Operation}, {m.DataType}, {m.Status}.");
        if (invalid.Length > 0) throw new InvalidDataException("A supported LiteRT operation failed independent validation.");
        var result = calibration.CreatePlanner().Execute(matrix.Region, matrix.Inputs, default, default);
        if (result.Target != cpu.Target ||
            !MemoryMarshal.Cast<byte, float>(result.Tensors.Single()).SequenceEqual(matrix.Expected.Single()))
            throw new InvalidDataException("A calibrated LiteRT region failed.");
        Console.WriteLine($"PASS LiteRT CPU discovery, {measurements.Count(m => m.Supported)} / {measurements.Length} " +
            "synthetic probes verified. Unsupported regions excluded and calibrated matrix routed.");
    }

    internal static void Verify(Fixture[] fixtures)
    {
        bool allowed = true;
        var cpu = new LiteRtRegionBackend(Processor.Cpu, () => allowed);
        var failed = new List<string>();
        foreach (var fixture in fixtures)
        {
            try { VerifyOne(fixture); }
            catch (Exception ex) when (ex is RegionUnavailableException or InvalidDataException)
            {
                failed.Add(fixture.Name);
                Console.Error.WriteLine($"FAIL {fixture.Name}: {ex.Message} {ex.InnerException?.Message}");
            }
        }
        if (failed.Count > 0) throw new InvalidDataException($"Native tests failed for {string.Join(", ", failed)}.");

        void VerifyOne(Fixture fixture)
        {
            using var compiled = cpu.Compile(fixture.Region, default);
            var outputs = compiled.Run(fixture.Inputs, default);
            if (outputs.Length != fixture.Expected.Length)
                throw new InvalidDataException($"Incorrect {fixture.Name} output count.");
            for (int i = 0; i < outputs.Length; ++i)
            {
                var actual = MemoryMarshal.Cast<byte, float>(outputs[i]);
                var expected = fixture.Expected[i];
                if (outputs[i].Length != expected.Length * sizeof(float))
                    throw new InvalidDataException($"Incorrect {fixture.Name} length.");
                for (int j = 0; j < actual.Length; j++)
                    if (!(Math.Abs(actual[j] - expected[j]) <= 2e-5f))
                        throw new InvalidDataException($"Incorrect {fixture.Name} output {i} at {j}. Got {actual[j]}, expected {expected[j]}.");
            }
            if (fixture.Name == "phone-conv")
            {
                ReadOnlySpan<float> replacement = [1, 0, 0, -1];
                var changed = compiled.Run([fixture.Inputs[0], MemoryMarshal.AsBytes(replacement).ToArray()], default);
                if (!MemoryMarshal.Cast<byte, float>(changed.Single()).SequenceEqual([-4f, -4f, -4f, -4f]))
                    throw new InvalidDataException("A previous convolution filter was reused.");
            }
            Console.WriteLine($"PASS LiteRT CPU {fixture.Name}, {fixture.Expected.Sum(t => t.Length)} FP32 values.");
            allowed = false;
            try
            {
                compiled.Run(fixture.Inputs, default);
                throw new InvalidDataException("A revoked device executed a region.");
            }
            catch (RegionUnavailableException ex) when (ex.Target == cpu.Target) { }
            finally { allowed = true; }
        }

        var speed = MatrixCalibration.Measure(cpu, () => true, default);
        if (speed is not > 0 || !double.IsFinite(speed.Value)) throw new InvalidDataException("CPU calibration failed.");
        Console.WriteLine(FormattableString.Invariant($"PASS MatrixCalibration {MatrixCalibration.Dimension}x{MatrixCalibration.Dimension} CPU {speed:F3} GFLOPS."));
        var chain = RegionCalibration.MeasureMatrixChain(new(cpu, 64L << 20), new(null, true), default);
        if (!chain.Supported || chain.Target != cpu.Target)
            throw new InvalidDataException($"Invalid signed FP32 matrix chain on LiteRT CPU: {chain.Status}.");
        Console.WriteLine($"PASS LiteRT CPU MatMul + bias + ReLU, four exact samples, {chain.InputBytes} B in, {chain.OutputBytes} B out.");

        // The native test distribution contains only the base runtime. Explicitly point its
        // plug-in search at an empty directory to ensure unavailable targets cannot report CPU work.
        string directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "no-accelerator-drivers")).FullName;
        if (Directory.EnumerateFileSystemEntries(directory).Any())
            throw new InvalidOperationException("The empty accelerator test directory contains files.");
        foreach (var processor in new[] { Processor.Gpu, Processor.Npu })
        {
            var backend = new LiteRtRegionBackend(processor, () => true, directory);
            try
            {
                using var session = backend.Compile(fixtures[0].Region, default);
                throw new InvalidDataException($"{processor} accepted a region without its driver.");
            }
            catch (RegionUnavailableException ex) when (ex.Target == backend.Target) { }
            if (MatrixCalibration.Measure(backend, () => true, default).HasValue)
                throw new InvalidDataException($"Calibration silently used another device for {processor}.");
            if (RegionCalibration.MeasureMatrixChain(new(backend, 64L << 20), new(null, true), default).Supported)
                throw new InvalidDataException($"Matrix chain silently used another device for {processor}.");
            Console.WriteLine($"PASS unavailable {processor} rejected without CPU fallback.");
        }
    }
}
