#if TEST_DIRECTML
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Xunit;

namespace InfiniteGPU.PartitionTests;

public sealed class NpuCalibrationTests
{
    [Theory]
    [InlineData(false, 0, 84, 78)]
    [InlineData(false, 1, 96, 90)]
    [InlineData(true, 0, 84, 78)]
    [InlineData(true, 1, 96, 90)]
    public void FullProbeOnCpuRejectsStaleAndCorruptResults(bool qdq, int sample, int first, int fourth)
    {
        const int size = ComputeCalibration.Dimension;
        using var session = InferenceDevices.CreateCpu(NpuCalibration.Model(qdq));
        using var results = session.Run([NpuCalibration.Input(qdq, sample)]);
        var value = results.Single();
        var output = InferenceTensors.Copy(value, size * size * sizeof(float));
        Assert.True(NpuCalibration.Correct(value, qdq, sample));
        Assert.True(NpuCalibration.Correct(output, qdq, sample));
        Assert.False(NpuCalibration.Correct(value, qdq, 1 - sample));
        Assert.False(NpuCalibration.Correct(output, qdq, 1 - sample));
        Assert.False(NpuCalibration.Correct(value, !qdq, sample));
        Assert.False(NpuCalibration.Correct(output, !qdq, sample));
        Assert.False(NpuCalibration.Correct(output with { Name = "x" }, qdq, sample));
        Assert.False(NpuCalibration.Correct(output with { Dimensions = [size * size] }, qdq, sample));
        Assert.False(NpuCalibration.Correct(output with { ElementType = "int8" }, qdq, sample));
        Assert.False(NpuCalibration.Correct(value, qdq, 2));
        Assert.False(NpuCalibration.Correct(output, qdq, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => NpuCalibration.Input(qdq, 2));

        // This interior element lies outside the three sample points checked by the old probe.
        const int row = size / 3 + 1, column = size / 2 - 3;
        if (qdq)
        {
            var bytes = Assert.IsType<byte[]>(output.Data);
            Assert.Equal((byte)first, bytes[0]);
            Assert.Equal((byte)fourth, bytes[3]);
            bytes[row * size + column] ^= 1;
            value.AsTensor<byte>()[row, column] ^= 1;
        }
        else
        {
            var values = Assert.IsType<float[]>(output.Data);
            Assert.Equal(first / 8f, values[0]);
            Assert.Equal(fourth / 8f, values[3]);
            values[row * size + column] = float.NaN;
            value.AsTensor<float>()[row, column] = float.NaN;
        }
        Assert.False(NpuCalibration.Correct(output, qdq, sample));
        Assert.False(NpuCalibration.Correct(value, qdq, sample));
    }

    private static NpuDevice Device(uint id) =>
        new(new("Intel NPU", "OpenVINOExecutionProvider", "Intel", null), 0x8086, id);

    [Fact]
    public void BothPrecisionsAreVerifiedPerPhysicalDeviceWithFloatingPerformanceFirst()
    {
        var calls = new List<(uint Id, bool Qdq)>();
        double? Measure(NpuDevice device, bool qdq, CancellationToken _)
        {
            calls.Add((device.DeviceId, qdq));
            return (device.DeviceId, qdq) switch
            {
                (1, false) or (2, true) => throw new NotSupportedException(),
                (1, true) => 5000,
                (2, false) => 2,
                (3, _) => 2,
                (4, false) => 3,
                (4, true) => null,
                _ => throw new InvalidOperationException("Unexpected candidate.")
            };
        }

        var first = Device(1);
        var second = Device(2);
        var best = NpuDevice.Pick([first, first, second], Measure, default);
        Assert.Equal([(1u, false), (1u, true), (2u, false), (2u, true)], calls);
        Assert.Equal(second.DeviceId, best!.DeviceId);
        Assert.Equal(2, best.Info.Gflops);
        Assert.False(best.QuantizedVerified);

        var fallback = NpuDevice.Pick([first], Measure, default);
        Assert.True(fallback!.QuantizedVerified);
        Assert.Null(fallback.Info.Gflops);
        var both = NpuDevice.Pick([second, Device(3)], Measure, default);
        Assert.True(both!.QuantizedVerified);
        Assert.Equal(2, both.Info.Gflops);
        Assert.Equal(4u, NpuDevice.Pick([both, Device(4)], Measure, default)!.DeviceId);
    }

    [Fact]
    public void FailedRecheckNeverCarriesOldEvidenceAcrossDriverChanges()
    {
        var old = Device(1) with { Info = Device(1).Info with { Gflops = 5 }, QuantizedVerified = true };
        Assert.Null(NpuDevice.Pick([old], (_, qdq, _) => qdq ? double.PositiveInfinity : double.NaN, default));
        Assert.Null(NpuDevice.Pick([old], (_, qdq, _) => qdq ? 0 : -1, default));
        Assert.Null(NpuDevice.Pick([old with { VendorId = 0x1414 }],
            (_, _, _) => throw new Exception("Software cannot be probed as a physical NPU."), default));
        var refreshed = NpuDevice.Pick([old], (_, qdq, _) => qdq ? 10 : null, default);
        Assert.Null(refreshed!.Info.Gflops);
        using var stop = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => NpuDevice.Pick([old], (_, qdq, _) =>
        {
            Assert.False(qdq);
            stop.Cancel();
            return 10;
        }, stop.Token));
    }

    private sealed class Clock : TimeProvider
    {
        internal long Now;
        internal bool ExpireTimers;
        public override long GetTimestamp() => Now;
        public override long TimestampFrequency => 1;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            base.CreateTimer(callback, state, ExpireTimers ? TimeSpan.Zero : dueTime, period);
    }

    [Fact]
    public async Task RegistrationRetriesFailuresAndRefreshesAnInitiallyEmptyCatalogWithoutPolling()
    {
        var clock = new Clock();
        int calls = 0;
        var catalog = new NpuDevice.CatalogRegistration(() =>
            ++calls == 1 ? Task.FromException(new IOException()) : Task.CompletedTask, clock);
        Assert.True(await catalog.WaitAsync(default));
        clock.Now = 59;
        Assert.True(await catalog.WaitAsync(default));
        Assert.Equal(1, calls);
        clock.Now = 60;
        Assert.True(await catalog.WaitAsync(default));
        Assert.Equal(2, calls);
        clock.Now += 899;
        Assert.True(await catalog.WaitAsync(default));
        Assert.Equal(2, calls);
        clock.Now++;
        Assert.True(await catalog.WaitAsync(default));
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task TimedOutCatalogCannotBeEnumeratedOrRegisteredConcurrently()
    {
        var clock = new Clock { ExpireTimers = true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var catalog = new NpuDevice.CatalogRegistration(() =>
        {
            Interlocked.Increment(ref calls);
            return release.Task;
        }, clock);
        Assert.False(await catalog.WaitAsync(default));
        clock.Now = 3600;
        Assert.False(await catalog.WaitAsync(default));
        clock.ExpireTimers = false;
        release.SetResult();
        Assert.True(await catalog.WaitAsync(default));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RegistrationIsSharedAndCallerCancellationCannotStartAnotherCatalogOperation()
    {
        var clock = new Clock();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var catalog = new NpuDevice.CatalogRegistration(() =>
        {
            Interlocked.Increment(ref calls);
            return release.Task;
        }, clock);
        var first = catalog.WaitAsync(default);
        clock.Now = 3600;
        using var stop = new CancellationTokenSource();
        var canceled = catalog.WaitAsync(stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.False(first.IsCompleted);
        release.SetResult();
        Assert.True(await first);
        Assert.True(await catalog.WaitAsync(default));
        Assert.Equal(1, calls);
    }
}
#endif
