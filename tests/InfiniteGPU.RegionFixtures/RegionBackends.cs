using System.Globalization;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.TestHost;

public static class RegionBackends
{
    public static OrtRegionBackend[] ForTests()
    {
        var backends = new List<OrtRegionBackend> { OrtRegionBackend.Cpu(1) };
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("INFINITEGPU_TEST_DML_ADAPTER") is { } gpu)
            backends.Add(OrtRegionBackend.DirectML(int.Parse(gpu, CultureInfo.InvariantCulture)));
        if (Environment.GetEnvironmentVariable("INFINITEGPU_TEST_NPU_PROVIDER") is { } name)
        {
            var npu = OrtEnv.Instance().GetEpDevices().Single(d =>
                d.EpName == name && d.HardwareDevice.Type == OrtHardwareDeviceType.NPU);
            backends.Add(OrtRegionBackend.Npu(npu));
        }
        return [.. backends];
    }
}
