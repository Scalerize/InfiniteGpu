using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static class ActivationReaderChecks
{
    internal static void Run(int megabytes)
    {
        if (megabytes < 0) throw new ArgumentOutOfRangeException(nameof(megabytes));
        long start = Tensor.TotalCount;
        set_num_threads(1);
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Activation-");
        try
        {
            using (var scope = NewDisposeScope()) new LiToFixture().Write(root.FullName);
            using var weights = new ModelWeights(new SafeTensorArchive(root.FullName), default);
            var limits = new PipelineRuntimeLimits { MaxActivationMiB = Math.Max(3, checked(megabytes + 1)) };
            PipelineStage[] stages = [new(0, 1, 0, 0), new(1, 1, 0, 0)];
            var source = LiToChecks.Context(root.FullName, weights, limits, new(stages));
            var target = LiToChecks.Context(root.FullName, weights, limits, new(stages, 1));
            Storage(source, target);
            using var guard = inference_mode();
            int width = Vector<float>.Count;
            foreach (int size in new[] { 1, width - 1, width, width + 1, 2 * width, 3 * width + 3 })
                Verify(source, target, size);
            if (megabytes > 0) Benchmark(source, target, megabytes);
        }
        finally { root.Delete(true); }
        if (Tensor.TotalCount != start) throw new InvalidDataException("Activation reader retained tensors.");
        Console.WriteLine("PASS finite extrema, NaN, signed infinities, exact storage, typed reads and gradients.");
    }

    private static void Storage(StageContext source, StageContext target)
    {
        long baseline = CpuStorage.LiveBytes;
        const int rows = 1024, width = 512;
        using (var scope = NewDisposeScope())
        {
            Send(source, target, ones([rows, width], ScalarType.Float32));
            var state = Read(target);
            if (state.dtype != ScalarType.Float32 || state.requires_grad || !state.is_contiguous() ||
                !state.is_cpu() || state.shape is not [rows, width] || OperatingSystem.IsWindows() &&
                CpuStorage.LiveBytes != baseline + rows * width * sizeof(float))
                throw new InvalidDataException("A streamed activation lost its native storage layout.");
            var view = state.transpose(0, 1);
            state.Dispose();
            view.requires_grad_(true);
            view.square().sum().backward();
            var gradient = view.grad ?? throw new InvalidDataException("Missing activation gradient.");
            if (gradient.min().item<float>() != 2 || gradient.max().item<float>() != 2)
                throw new InvalidDataException("The activation gradient changed.");
            foreach (var value in new[] { tensor(42), tensor(43L) })
            {
                Send(source, target, value);
                var read = Read(target);
                if (read.dtype != value.dtype || !read.bytes.SequenceEqual(value.bytes))
                    throw new InvalidDataException("An integer activation changed.");
            }
        }
        if (CpuStorage.LiveBytes != baseline) throw new InvalidDataException("The reader retained native storage.");
    }

    private static void Verify(StageContext source, StageContext target, int size)
    {
        using var scope = NewDisposeScope();
        var values = zeros([size], ScalarType.Float32);
        var data = MemoryMarshal.Cast<byte, float>(values.bytes);
        data[0] = float.MinValue;
        data[^1] = float.MaxValue;
        if (size > 2) data[1] = float.Epsilon;
        Send(source, target, values);
        if (!Read(target).bytes.SequenceEqual(values.bytes)) throw new InvalidDataException("Finite activation changed.");
        foreach (var invalid in (ReadOnlySpan<float>)[float.NaN, float.NegativeInfinity, float.PositiveInfinity])
        for (int i = 0; i < size; ++i)
        {
            using var test = NewDisposeScope();
            float previous = data[i];
            data[i] = invalid;
            Send(source, target, values);
            data[i] = previous;
            try { Read(target); }
            catch (InvalidDataException e) when (e.Message == "Non-finite activation value.") { continue; }
            throw new InvalidDataException("A non-finite value passed activation validation.");
        }
    }

    private static void Send(StageContext source, StageContext target, Tensor value)
    {
        using (var output = new ActivationStream(source, true)) output.Write(value);
        File.Move(source.OutputPath, target.InputPath, true);
    }

    private static Tensor Read(StageContext target)
    {
        using var stream = new ActivationStream(target, false);
        var result = stream.Read(1)[0];
        stream.ExpectEnd();
        return result;
    }

    private static void Benchmark(StageContext source, StageContext target, int megabytes)
    {
        long size = ((long)megabytes << 20) / sizeof(float);
        using (var scope = NewDisposeScope()) Send(source, target, ones([size], ScalarType.Float32));
        double[] elapsed = new double[5];
        for (int i = 0; i < elapsed.Length; ++i)
        {
            using var scope = NewDisposeScope();
            long start = Stopwatch.GetTimestamp();
            if (Read(target).numel() != size) throw new InvalidDataException("Incomplete activation.");
            elapsed[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Array.Sort(elapsed);
        using var process = Process.GetCurrentProcess();
        Console.WriteLine($"{megabytes} MiB on one CPU thread, median read and validation {elapsed[2]:F2} ms " +
            $"({elapsed[0]:F2}-{elapsed[^1]:F2}), process peak working set {process.PeakWorkingSet64 / 1048576d:F1} MiB.");
    }
}
