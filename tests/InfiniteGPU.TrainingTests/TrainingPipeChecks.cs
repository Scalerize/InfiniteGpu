using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Training;
using InfiniteGPU.Training;

namespace InfiniteGPU.TrainingTests;

/// <summary>Protocol-only regression checks. No process or temporary file is needed.</summary>
internal static class TrainingPipeChecks
{
    internal static async Task RunAsync()
    {
        await CheckBatchSymbolsAsync();
        await CheckFramingAsync();
        await CheckTransferAsync();
        await CheckDownloadsAsync();
        Console.WriteLine("PASS bounded binary pipe, fragmented reads, tensor slices, deferred downloads, invalid report and digest rejection");
    }

    private static async Task CheckBatchSymbolsAsync()
    {
        (string Name, string?[] Shape)[] legacy = [("x", ["batch", null]), ("label", ["B"])];
        Check(TrainingInputAxes.SharedNames(legacy).Count == 0);
        Check(TrainingInputAxes.SharedNames([("x", [null, null]), ("label", [string.Empty])]).Count == 0);
        await RejectAsync<NotSupportedException>(() =>
            Task.FromResult(TrainingInputAxes.SharedNames(legacy, requireSingleAxis: true)));
        await RejectAsync<NotSupportedException>(() =>
            Task.FromResult(TrainingInputAxes.SharedNames([.. legacy, ("bias", [null])])));
        await RejectAsync<NotSupportedException>(() =>
            Task.FromResult(TrainingInputAxes.SharedNames([("x", ["batch", null]), ("mask", [null, "batch"])])));
    }

    private static async Task CheckFramingAsync()
    {
        using var buffer = new MemoryStream();
        var ready = new TrainingEvent(MaximumMinutes: 10);
        TrainingWire.SendEvent(buffer, ready);
        var frame = buffer.ToArray();
        TrainingWire.SendEvent(buffer, new TrainingEvent(Progress: 0));
        using var source = new FragmentedStream(buffer.ToArray());
        Check(await EventAsync(source) == ready && source.Position == frame.Length);
        Check(await EventAsync(source) == new TrainingEvent(Progress: 0));
        await RejectAsync<EndOfStreamException>(() => EventAsync(new MemoryStream(frame[..^1])));
        await RejectAsync<EndOfStreamException>(() => EventAsync(new MemoryStream(frame[..4])));
        await RejectAsync<InvalidDataException>(() => EventAsync(new MemoryStream("unexpected log line"u8.ToArray())));
        foreach (int length in new[] { -1, 0, TrainingWire.EventBytes + 1, int.MaxValue })
        {
            BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), length);
            using var invalid = new MemoryStream(frame);
            await RejectAsync<InvalidDataException>(() => EventAsync(invalid));
            Check(invalid.Position == 8); // reject before reading or allocating a body
        }
    }

    private static Task<TrainingEvent> EventAsync(Stream stream) =>
        TrainingWire.ReadAsync(stream, TrainingJson.Default.TrainingEvent, TrainingWire.EventBytes, default);

    private static async Task CheckTransferAsync()
    {
        var random = new Random(987);
        byte[] model = new byte[TrainingWire.FragmentBytes * 2 + 23];
        random.NextBytes(model);
        using var pool = new TrainingWorkerPool(TimeSpan.Zero, 0, artifactByteLimit: model.Length);
        var round = TrainingShardPlanner.FirstRound(1, 1);
        var inputs = new TrainingInputs(model, [6], pool);
        var seed = inputs.SetSource([7, 8], null, [], round, null);
        int[] data = Enumerable.Range(0, 41000).ToArray();
        inputs.AddRows<int>(data.AsMemory(3, data.Length - 6));
        var job = new TrainingJob(round, 0, 1, 1, 0, 1, 0.1m, seed, inputs.GraphSha256, seed, []);
        var request = inputs.Request(job, false, null);
        using var buffer = new BoundedStream();
        await TrainingWire.WriteRequestAsync(buffer, request, default);
        long headerBytes = buffer.Length;
        await inputs.SendAsync(buffer, request, default);
        Check(request.InputBytes.Sum() == buffer.Length - headerBytes);
        buffer.Position = 0;
        var parsed = await TrainingWire.ReadAsync(buffer, TrainingJson.Default.TrainingRequest, TrainingWire.CommandBytes, default);
        Check(parsed.Id == request.Id && parsed.InputBytes.SequenceEqual(request.InputBytes));
        Check(buffer.GetBuffer()[3] == 1);
        using var shared = new MemoryStream();
        await TrainingWire.WriteRequestAsync(shared, request with
        {
            Job = job with { Tensors = [new TrainingTensor("gain", 1, []) { Shared = true }] }
        }, default);
        Check(shared.GetBuffer()[3] == 2);
        shared.Position = 0;
        var accepted = await TrainingWire.ReadAsync(shared, TrainingJson.Default.TrainingRequest, TrainingWire.CommandBytes, default);
        Check(accepted.Job.Tensors is [{ Shared: true, Dimensions.Length: 0 }]);
        shared.GetBuffer()[3] = 1;
        shared.Position = 0;
        await RejectAsync<InvalidDataException>(() =>
            TrainingWire.ReadAsync(shared, TrainingJson.Default.TrainingRequest, TrainingWire.CommandBytes, default));
        var large = Enumerable.Repeat(new TrainingTensor(new string('f', 4096), 1, [1]), 1100).ToArray();
        using var rejected = new MemoryStream();
        await RejectAsync<InvalidDataException>(() => TrainingWire.WriteRequestAsync(rejected,
            request with { Job = job with { Tensors = large } }, default));
        Check(rejected.Length == 0);
        Check(buffer.Position == headerBytes && buffer.GetBuffer().AsSpan((int)headerBytes, model.Length).SequenceEqual(model));
        int offset = (int)headerBytes + model.Length + 3;
        Check(buffer.GetBuffer().AsSpan(offset, (int)buffer.Length - offset)
            .SequenceEqual(MemoryMarshal.AsBytes(data.AsSpan(3, data.Length - 6))));

        var report = new TrainingCheckpointReportDto
        {
            RoundIndex = 0, ShardIndex = 0, SampleCount = 1, TotalSampleCount = 1, BatchCount = 1,
            OptimizerSteps = 1, MeanLoss = 0.25, SourceSha256 = seed, GraphSha256 = inputs.GraphSha256,
            WorkloadSha256 = seed, CheckpointSha256 = Digest(model), CheckpointBytes = model.Length
        };
        using var reader = new FragmentedStream(model);
        var result = await inputs.ReceiveAsync(reader, job, report, default);
        Check(result.Checkpoint.SequenceEqual(model));
        reader.Position = 0;
        await RejectAsync<InvalidDataException>(() => inputs.ReceiveAsync(reader, job,
            report with { CheckpointBytes = model.Length + 1 }, default));
        await RejectAsync<InvalidOperationException>(() => inputs.ReceiveAsync(reader, job,
            report with { RoundIndex = 1 }, default));
        await RejectAsync<InvalidDataException>(() => inputs.ReceiveAsync(reader, job,
            report with { GraphSha256 = seed }, default));
        Check(reader.Position == 0);
        await RejectAsync<EndOfStreamException>(() => inputs.ReceiveAsync(new MemoryStream(model[..^1]), job, report, default));
        model[^1] ^= 1;
        await RejectAsync<InvalidDataException>(() => inputs.ReceiveAsync(reader, job, report, default));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await RejectAsync<OperationCanceledException>(() => inputs.SendAsync(Stream.Null, request, cts.Token));
    }

    private static async Task CheckDownloadsAsync()
    {
        const string privateLocator = "private-storage-locator";
        byte[] basis = [4, 5, 6];
        var first = TrainingShardPlanner.FirstRound(2, 1);
        var round = first with
        {
            Index = 1, EpochOffset = 1, ParameterParentSha256 = Digest(basis),
            BaseCheckpoint = new TrainingBaseCheckpoint(privateLocator, Digest(basis), basis.Length)
        };
        int downloads = 0;
        var inputs = new TrainingInputs([1], [2], null);
        var seed = inputs.SetSource([3], null, [], round, (location, _) =>
        {
            Check(location == privateLocator);
            ++downloads;
            return Task.FromResult(basis);
        });
        var job = new TrainingJob(round, 0, 1, 1, 0, 1, 0.1m, seed, inputs.GraphSha256, seed, []);
        var hot = inputs.Request(job, true, Digest(basis));
        var cold = inputs.Request(job, false, null);
        using var output = new BoundedStream();
        await TrainingWire.WriteRequestAsync(output, hot, default);
        Check(!Encoding.UTF8.GetString(output.ToArray()).Contains(privateLocator) &&
            cold.Job.Round.BaseCheckpoint?.FileUrl == TrainingFiles.Basis && job.Round.BaseCheckpoint?.FileUrl == privateLocator);
        await inputs.SendAsync(output, hot, default);
        Check(hot.InputBytes[4] == 0 && downloads == 0);
        await inputs.SendAsync(output, cold, default);
        Check(cold.InputBytes[4] == basis.Length && downloads == 1);
        basis[0] ^= 1;
        await RejectAsync<InvalidDataException>(() => inputs.SendAsync(output, cold, default));
    }

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static async Task RejectAsync<T>(Func<Task> run) where T : Exception
    {
        try { await run(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    private static void Check(bool value)
    {
        if (!value) throw new InvalidOperationException("Training pipe invariant violated.");
    }

    private sealed class BoundedStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Length <= TrainingWire.FragmentBytes);
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes, false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Check(buffer.Length <= TrainingWire.FragmentBytes);
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], cancellationToken);
        }
    }
}
