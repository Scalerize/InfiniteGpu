#if TEST_DIRECTML
using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using Xunit;
using Xunit.Abstractions;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class AcceleratorTests(ITestOutputHelper output)
{
    private static AdapterSnapshot Candidate(int index, uint vendor, double memory = 2) =>
        new(index, index + 10, vendor, new GpuInfosDto("Test", WindowsAdapter.Vendor(vendor), memory, memory,
            AdapterIndex: index, AdapterLuid: index + 10));

    [Fact]
    public async Task DisplayDeadlineDoesNotCancelSharedDiscoveryOrBypassCapabilityChecks()
    {
        var driver = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await AcceleratorSelection.WaitForDisplayAsync(driver.Task, TimeSpan.Zero);
        Assert.False(driver.Task.IsCompleted);
        var publication = driver.Task.WaitAsync(TimeSpan.FromSeconds(5));
        using var leave = new CancellationTokenSource();
        var abandoned = driver.Task.WaitAsync(leave.Token);
        leave.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        Assert.False(publication.IsCompleted);
        Assert.True(driver.TrySetResult());
        await publication;
        await AcceleratorSelection.WaitForDisplayAsync(driver.Task, TimeSpan.Zero);
    }

    [Fact]
    public void SelectionFollowsMeasuredThroughputAndRespectsExplicitChoice()
    {
        AdapterSnapshot[] inventory =
        [
            Candidate(0, 0x8086), Candidate(1, 0x1002, 8), Candidate(2, 0x10de, 12),
            Candidate(3, 0x1414), Candidate(4, 0x8086), Candidate(5, 0x1002)
        ];
        static double? Measure(AdapterSnapshot gpu) => gpu.Index switch
        {
            0 => 10, 1 => 150, 2 => null, 3 => throw new InvalidOperationException("Software must be ignored."),
            4 => double.NaN, 5 => double.PositiveInfinity, _ => 0
        };
        var chosen = AcceleratorSelection.Pick(inventory, -2, Measure);
        Assert.Equal(1, chosen?.Index);
        Assert.Equal("AMD", chosen?.Info.Vendor);
        Assert.Equal(11L, chosen?.Luid);
        Assert.Equal(150, chosen?.Info.Gflops);
        Assert.Equal(0, AcceleratorSelection.Pick(inventory, 0, Measure)?.Index);
        Assert.Null(AcceleratorSelection.Pick(inventory, 2, Measure));
        Assert.Null(AcceleratorSelection.Pick(inventory, -1, _ => throw new InvalidOperationException()));
        Assert.Equal(2, AcceleratorSelection.Pick(inventory, -2, _ => 1)?.Index);
        Assert.Equal(1, AcceleratorSelection.Pick(
            [Candidate(0, 0x8086, 0), Candidate(1, 0x1002, 4)], -2, a => a.Index == 0 ? 500 : 100)?.Index);
        Assert.Equal("NVIDIA", WindowsAdapter.Vendor(0x10DE));
    }

    [Theory]
    [InlineData("OpenVINOExecutionProvider", 0x8086)]
    [InlineData("QNNExecutionProvider", 0x5143)]
    [InlineData("VitisAIExecutionProvider", 0x1022)]
    public void MultiDeviceProvidersMustActuallyIdentifyAnNpu(string provider, uint vendor)
    {
        Assert.True(NpuDevice.Allowed(provider, OrtHardwareDeviceType.NPU, vendor));
        Assert.False(NpuDevice.Allowed(provider, OrtHardwareDeviceType.CPU, vendor));
        Assert.False(NpuDevice.Allowed(provider, OrtHardwareDeviceType.GPU, vendor));
        Assert.False(NpuDevice.Allowed(provider, OrtHardwareDeviceType.NPU, 0x1414));
        Assert.False(NpuDevice.Allowed("DmlExecutionProvider", OrtHardwareDeviceType.NPU, vendor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FloatingAndQuantizedProbeArithmeticWorksButCpuCannotPassPlacement(bool quantized)
    {
        using var session = InferenceDevices.CreateCpu(NpuCalibration.Model(quantized));
        Assert.True(NpuCalibration.Run(session, quantized, default) > 0);
        var absent = new NpuDevice(new("Intel NPU", "OpenVINOExecutionProvider", "Intel", null), 0x8086, uint.MaxValue);
        Assert.False(absent.HasPlacement(session));
        Assert.Null(absent.Recheck(default));
        Assert.Throws<NotSupportedException>(() => absent.CreateSession(Chain(1).ToByteArray(), strict: true));
    }

    [Fact]
    public async Task SelectionAndInferenceReferToTheSamePhysicalAdapter()
    {
        using var api = new ArtifactLoopback();
        var chosen = AcceleratorSelection.For(api.Settings, api.Settings.DirectMlAdapterIndex);
        Assert.Same(chosen, AcceleratorSelection.For(api.Settings, api.Settings.DirectMlAdapterIndex));
        var discovery = chosen.InitializeAsync();
        Assert.Same(discovery, chosen.InitializeAsync());
        await Task.WhenAll(chosen.PrepareForDisplayAsync(), discovery);
        var gpu = chosen.GpuMetrics();
        output.WriteLine($"Actual device: {gpu.Name}, DXGI {gpu.AdapterIndex}, {gpu.Gflops:F2} GFLOP/s; NPU: {chosen.NpuMetrics()?.Provider ?? "none"}.");
        Assert.True(chosen.IsGpuReady);
        Assert.Equal(chosen.SelectedGpuIndex, gpu.AdapterIndex);
        Assert.Equal(chosen.SelectedGpuLuid, gpu.AdapterLuid);
        Assert.True(gpu.Gflops > 0);
        var selected = WindowsAdapter.Enumerate(gpu.AdapterIndex!.Value).Single();
        Assert.Null(WindowsAdapter.Read(selected with { Luid = -selected.Luid }));
        using var sessions = new InferenceSessionCache(api.Settings, InferenceDevices.CreateCpu,
            chosen.CreateGpu, chosen.CreateNpu, chosen.VerifyGpu, chosen.VerifyNpu);
        var input = Input("x0", Enumerable.Range(0, 64).Select(i => (float)i).ToArray(), 1, 64);
        var model = Chain(3).ToByteArray();
        var task = Guid.NewGuid();
        var accelerated = await sessions.ExecuteAsync(model, [input], default, task, allowGpu: true, requireAccelerator: true);
        var cpu = await sessions.ExecuteAsync(model, [input], default, task);
        Assert.Equal("gpu", accelerated.Device);
        Assert.Equal("cpu", cpu.Device);
        Assert.Equal((float[])cpu.Outputs.Single().Data!, (float[])accelerated.Outputs.Single().Data!);
        if (!chosen.IsNpuReady)
        {
            var fallback = await sessions.ExecuteAsync(model, [input], default, task, allowNpu: true);
            Assert.Equal("cpu", fallback.Device);
            Assert.Null(chosen.NpuMetrics());
        }
    }
}
#endif
