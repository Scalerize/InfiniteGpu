using System.Diagnostics;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

internal static partial class PositionTableChecks
{
    private const int Rows = 65536;
    private const int Tail = 16;
    private const long MiB = 1 << 20;
    private const string Key = "embeddings.position_embeddings.weight";

    private static void VerifyStorage(bool large)
    {
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-Positions-");
        try
        {
            int width = large ? 1024 : 64;
            var archive = WriteTable(temp, width);
            var position = archive.Resolve(Key);
            long bytes = checked((long)Rows * width * sizeof(float));
            var network = new PipelineNetwork(PipelineFamily.Encoder, 1, width, width * 2, 4, Rows);
            var layout = network.Measure(archive.Tensors, 0);
            long tile = Math.Min(bytes, PipelinePlanner.ConversionBufferBytes);
            long before = CpuStorage.LiveBytes;
            foreach (bool stream in new[] { true, false })
            {
                long reserved = stream ? tile : bytes;
                var pc = new PipelineDevice(Guid.NewGuid(), reserved + 64 * MiB, position.Length, 10, 100, 1, false);
                var planner = new DevicePlanner(layout, 64 * MiB, new long[network.Blocks], [pc], 0, 0);
                var plan = planner.PlanWithStreaming(0, 1, 1, 1).Single();
                Require(plan.Stage.MemoryBytes == reserved + 64 * MiB && plan.Stage.DownloadBytes == position.Length &&
                    plan.StreamFromBytes == (stream ? bytes : 0), "Position reader cost disagrees with placement.");
                Measure(archive, width, plan.StreamFromBytes, bytes);
                Require(CpuStorage.LiveBytes == before, "A position tensor outlived its weights.");
            }
        }
        finally { temp.Delete(true); }
    }

    private static SafeTensorArchive WriteTable(DirectoryInfo temp, int width)
    {
        string path = Path.Combine(temp.FullName, "model.safetensors");
        var slice = new WeightSlice(Key, path, 0, checked((long)Rows * width * sizeof(ushort)), "F16", [Rows, width]);
        using (var output = new BinaryWriter(File.Create(path)))
        {
            output.Write(HubClient.CompactHeader([slice]));
            output.BaseStream.Seek((Rows - Tail) * (long)width * sizeof(ushort), SeekOrigin.Current);
            for (int row = Rows - Tail; row < Rows; row++)
                for (int column = 0; column < width; column++)
                    output.Write((Half)Pattern(row, column));
        }
        return new SafeTensorArchive(temp.FullName);
    }

    private static void Measure(SafeTensorArchive archive, int width, long threshold, long bytes)
    {
        using var process = Process.GetCurrentProcess();
        using var scope = NewDisposeScope();
        int reads = 0;
        var source = ones(1, Tail, width);
        using var store = new ModelWeights(archive, default, streamFromBytes: threshold) { ObserveRead = _ => reads++ };
        long baseline = CpuStorage.LiveBytes;
        long baselinePrivate = process.PrivateMemorySize64;
        for (int n = 1; n <= Tail; n++)
        {
            using var batch = NewDisposeScope();
            var view = source.narrow(1, 0, n);
            var result = store.AddPositions(view, Key, Rows - n);
            Check(result, Rows - n);
            var copy = view.clone();
            store.AddPositionsInPlace(copy, Key, Rows - n);
            Equal(copy, result);
        }
        long retained = CpuStorage.LiveBytes - baseline;
        process.Refresh();
        Require(reads == (threshold > 0 ? 0 : 1), "Repeated position queries materialized a table.");
        if (OperatingSystem.IsWindows())
            Require(retained == (threshold > 0 ? 0 : bytes), "Resident position bytes disagree with the planner.");
        if (threshold > 0) Invalid(() => _ = store[Key]);
        Console.WriteLine($"{Rows}x{width} F16 stream={threshold > 0} rows=272 fullReads={reads}, " +
            $"retained={retained} B, private delta={process.PrivateMemorySize64 - baselinePrivate} B, " +
            $"process peak={process.PeakWorkingSet64} B.");
    }
}
