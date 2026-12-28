using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.OnnxRuntime;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Mobile.Bridge;

/// <summary>Only EPs already registered in this process. No downloaded code or vendor-name heuristics.</summary>
internal static class AndroidOrtTargets
{
    internal static IEnumerable<IRegionBackend> Create(Func<bool> allowed)
    {
        if (!allowed()) return [];
        var candidates = new List<IRegionBackend>(2);
        try
        {
            foreach (var device in OrtEnv.Instance().GetEpDevices())
            {
                if (candidates.Count >= 2 || !allowed()) break;
                if (device.HardwareDevice.Type != OrtHardwareDeviceType.NPU) continue;
                try
                {
                    var backend = OrtRegionBackend.Npu(device);
                    if (candidates.All(c => c.Target != backend.Target)) candidates.Add(backend);
                }
                catch (NotSupportedException) { }
            }
        }
        catch (Exception ex) when (ex is OnnxRuntimeException or DllNotFoundException or
            EntryPointNotFoundException or TypeInitializationException or NotSupportedException)
        {
            // The packaged CPU provider can still work on Android without the EP device API.
        }
        return candidates;
    }
}
