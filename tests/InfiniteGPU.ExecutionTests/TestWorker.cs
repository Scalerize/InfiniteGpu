using System.Text.Json;
using InfiniteGPU.Compute.Hub;

namespace InfiniteGPU.ExecutionTests;

internal static class TestWorker
{
    internal static HardwareCapabilitiesDto Onnx(long ram, long disk) => new()
    {
        DeviceKind = ClientDeviceKind.Desktop,
        OperatingSystem = DeviceOperatingSystem.Windows,
        ProtocolVersion = HardwareCapabilitiesDto.ProfileProtocol,
        KernelRuntime = KernelRuntimeDto.Current,
        Engines = new(WorkerEngineProfileDto.Revision)
        {
            OnnxInference = true,
            OnnxTraining = true,
            AcceleratorsAllowed = false,
            Limits = new(ram, 0, disk, null)
        },
        ExecutionProvider = "cpu",
        MaxConcurrentTasks = 1,
        TotalRamBytes = ram,
        TotalDiskBytes = disk
    };

    internal static HardwareCapabilitiesDto Language(Entity.Device device) => new()
    {
        DeviceKind = ClientDeviceKind.Desktop,
        OperatingSystem = DeviceOperatingSystem.Windows,
        ProtocolVersion = HardwareCapabilitiesDto.ProfileProtocol,
        ExecutionProvider = "cpu",
        SupportsLanguage = true,
        SupportsPipelines = device.SupportsPipelines,
        PipelineRuntime = device.SupportsPipelines ? PipelineBundle.Runtime : null,
        LanguageMemoryBytes = device.LanguageMemoryBytes,
        LanguageCacheBytes = device.LanguageCacheBytes,
        TotalRamBytes = device.TotalRamBytes,
        AvailableRamBytes = device.AvailableRamBytes,
        TotalDiskBytes = device.AvailableDiskBytes,
        AvailableDiskBytes = device.AvailableDiskBytes,
        MaxConcurrentTasks = device.MaxConcurrentTasks,
        Engines = new(WorkerEngineProfileDto.Revision)
        {
            LoraTraining = true,
            AcceleratorsAllowed = false,
            Limits = new(device.TotalRamBytes, 0, device.AvailableDiskBytes, null)
        }
    };

    internal static void RecordLanguage(Entity.Device device)
    {
        var offer = Language(device);
        device.ProtocolVersion = offer.ProtocolVersion;
        device.ExecutionProvider = offer.ExecutionProvider;
        device.HardwareCapabilitiesJson = JsonSerializer.Serialize(offer, JsonSerializerOptions.Web);
    }
}
