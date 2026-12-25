using System.Buffers.Binary;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(8000)]
    [InlineData(65536)]
    public async Task PrivatePhasesReadOnlyAssignedMatricesAcrossForwardAndBackward(int spare)
    {
        var (manifest, data) = PhaseFixture();
        var stage = manifest.Stage;
        long minimum = PipelinePlanner.DiskBytes(stage.Config.Shape, stage.Workload, stage.Layers);
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        Assert.True(minimum < total);
        long capacity = minimum + spare;
        string directory = Target(0);
        using var cache = new TensorCache(_directory, capacity);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, data)));
        using var hub = new HubClient(handler);
        var host = await cache.OpenPhasesAsync(hub, manifest, Memory, directory, default);
        var plan = new WeightPhasePlan(stage, capacity);
        Assert.True(plan.FixedBytes + plan.LargestBytes <= capacity);
        Assert.Equal(capacity >= total, host.Count == 0);
        Assert.Equal(plan.Groups.Length, host.Count);
        Assert.Equal(plan.FixedBytes, host.Transfer.AssignedBytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => host.LoadAsync(-1, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => host.LoadAsync(host.Count, default));
        int moves = 0;
        long expected = plan.FixedBytes;
        using var source = new PhasedWeights(directory, stage, host.Capacity, (i, ct) =>
        {
            host.LoadAsync(i, ct).GetAwaiter().GetResult();
            moves++;
            var phase = SafeTensorArchive.ReadPhase(directory, plan.Groups[i]);
            long bytes = phase.Tensors.Sum(t => t.Length);
            expected += bytes;
            Assert.True(plan.FixedBytes + bytes + CachedBytes() <= capacity);
        });
        var shapes = WeightLayout.ForStage(stage.Config.Shape, stage.Layers, false).ToArray();
        foreach (var t in shapes.Concat(shapes.Reverse()))
        {
            var slice = manifest.Weights.Single(w => w.Slice.Name == t.Name).Slice;
            if (!source.Deferred(t.Name))
            {
                var ready = source.Resolve(t.Name);
                using var input = File.OpenRead(ready.File);
                input.Position = ready.Offset;
                var bytes = new byte[checked((int)ready.Length)];
                input.ReadExactly(bytes);
                Assert.Equal(data.AsSpan((int)slice.Offset, bytes.Length).ToArray(), bytes);
                continue;
            }
            using var reader = source.Projection(t, null)!;
            var rows = new float[reader.Rows * reader.Columns];
            reader.ReadRows(0, reader.Rows, rows, default);
            for (int i = 0; i < rows.Length; i++)
            {
                uint value = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan((int)slice.Offset + i * 2));
                Assert.Equal(value << 16, BitConverter.SingleToUInt32Bits(rows[i]));
            }
        }
        Assert.Equal(Math.Max(0, 2 * host.Count - 1), moves);
        Assert.Equal(expected, host.Transfer.AssignedBytes);
        Assert.Equal(expected, host.Transfer.DownloadedBytes + host.Transfer.ReusedBytes);
        Assert.Equal(host.Transfer.DownloadedBytes, handler.Requests.Sum(r => r.To - r.From + 1));
        Assert.Equal(host.Transfer.Requests, handler.Requests.Count);
        Assert.Equal(host.Count == 0 ? 1 : 2, Directory.GetFiles(directory).Length);
        if (capacity < total) Assert.Empty(TensorCache.ProviderInventory(_directory));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PrivateReservationDoesNotReduceTheProviderCache(bool whole)
    {
        var (manifest, data) = PhaseFixture();
        var stage = manifest.Stage;
        long total = manifest.Weights.Sum(t => t.Slice.Length);
        long capacity = whole ? total : PipelinePlanner.DiskBytes(stage.Config.Shape, stage.Workload, stage.Layers);
        long quota = total + capacity;
        using var cache = new TensorCache(_directory, quota);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, data)));
        using var hub = new HubClient(handler);
        await cache.FetchAsync(hub, manifest, Memory, default, recordProvider: true);
        int requested = handler.Requests.Count;
        var host = await cache.OpenPhasesAsync(hub, manifest, Memory, Target(1), default, archiveCapacity: capacity);
        Assert.Equal(capacity, host.Capacity);
        Assert.Equal(whole, host.Count == 0);
        for (int i = 0; i < host.Count; i++) await host.LoadAsync(i, default);
        Assert.Equal(requested, handler.Requests.Count);
        Assert.Equal(total, host.Transfer.ReusedBytes);
        Assert.Equal(total, CachedBytes());
        Assert.Single(TensorCache.ProviderInventory(_directory));
        await Assert.ThrowsAsync<IOException>(() =>
            cache.OpenPhasesAsync(hub, manifest, Memory, Target(2), default, archiveCapacity: quota + 1));
    }

    [Fact]
    public async Task PrivatePhasesNeverAdvertisePreviouslyWarmLayersAfterEviction()
    {
        var (manifest, data) = PhaseFixture();
        var stage = manifest.Stage;
        long minimum = PipelinePlanner.DiskBytes(stage.Config.Shape, stage.Workload, stage.Layers);
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(Slice(req, data))));
        using (var cold = new TensorCache(_directory, 2 * manifest.Weights.Sum(t => t.Slice.Length)))
            await cold.FetchAsync(hub, manifest, Memory, default, recordProvider: true);
        Assert.Single(TensorCache.ProviderInventory(_directory));

        using var warm = new TensorCache(_directory, minimum);
        string directory = Target(1);
        var host = await warm.OpenPhasesAsync(hub, manifest, Memory, directory, default);
        Assert.True(host.Transfer.ReusedBytes > 0);
        Assert.Empty(TensorCache.ProviderInventory(_directory));
        for (int i = 0; i < host.Count; i++)
        {
            await host.LoadAsync(i, default);
            Assert.True(File.Exists(Path.Combine(directory, WeightPhasePlan.FileName)));
            Assert.Empty(TensorCache.ProviderInventory(_directory));
        }
    }

    [Fact]
    public async Task PhaseCancellationAndRetryKeepThePermanentArchive()
    {
        var (manifest, data) = PhaseFixture();
        var stage = manifest.Stage;
        long minimum = PipelinePlanner.DiskBytes(stage.Config.Shape, stage.Workload, stage.Layers);
        using var stop = new CancellationTokenSource();
        bool interrupt = false;
        using var hub = new HubClient(new Handler((req, _, _) =>
        {
            if (interrupt) stop.Cancel();
            return Task.FromResult(Slice(req, data));
        }));
        using var cache = new TensorCache(_directory, minimum);
        string directory = Target(0);
        var host = await cache.OpenPhasesAsync(hub, manifest, Memory, directory, default);
        byte[] permanent = await File.ReadAllBytesAsync(Path.Combine(directory, "model.safetensors"));
        await host.LoadAsync(0, default);
        var previous = host.Transfer;
        await host.LoadAsync(0, default);
        Assert.Equal(previous, host.Transfer);
        interrupt = true;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.LoadAsync(1, stop.Token));
        Assert.Equal(previous, host.Transfer);
        Assert.False(File.Exists(Path.Combine(directory, WeightPhasePlan.FileName)));
        Assert.Empty(Directory.GetFiles(_directory, "*.incoming"));
        interrupt = false;
        await host.LoadAsync(1, default);
        Assert.True(host.Transfer.DownloadedBytes > previous.DownloadedBytes);
        Assert.Equal(permanent, await File.ReadAllBytesAsync(Path.Combine(directory, "model.safetensors")));
    }

    [Fact]
    public async Task InvalidWeightPhasesFailBeforeMakingAnyRemoteCall()
    {
        var (manifest, data) = PhaseFixture();
        var stage = manifest.Stage;
        long minimum = PipelinePlanner.DiskBytes(stage.Config.Shape, stage.Workload, stage.Layers);
        var handler = new Handler((req, _, _) => Task.FromResult(Slice(req, data)));
        using var hub = new HubClient(handler);
        using (var small = new TensorCache(_directory, minimum - 1))
            await Assert.ThrowsAsync<IOException>(() => small.OpenPhasesAsync(hub, manifest, Memory, Target(0), default));
        using var cache = new TensorCache(_directory, minimum);
        var duplicate = manifest with { Weights = [.. manifest.Weights, manifest.Weights[0]] };
        await Assert.ThrowsAsync<InvalidDataException>(() => cache.OpenPhasesAsync(hub, duplicate, Memory, Target(1), default));
        var mode = stage.Workload with { StreamWeights = false };
        Assert.Throws<InvalidDataException>(() => mode.Validate(stage.Config.Shape));
        Assert.Empty(handler.Requests);
        Assert.Empty(Directory.GetFiles(Target(0)));
        Assert.Empty(Directory.GetFiles(Target(1)));
    }

    private static (HubManifest Manifest, byte[] Data) PhaseFixture(bool tied = false)
    {
        var (manifest, data) = Fixture(gap: 5, layers: 4, tied: tied);
        var job = manifest.Stage.Workload with { StreamWeights = true, PhaseWeights = true, SourceWeightBytes = 2 };
        return (manifest with { Stage = manifest.Stage with { Workload = job } }, data);
    }
}
