using System;
using System.Threading.Tasks;
using Microsoft.Windows.AI.MachineLearning;

namespace InfiniteGPU.Desktop.Services;

// Register the installed providers independently in WinUI and in the isolated inference worker.
internal sealed partial record NpuDevice
{
    static partial void RegisterInstalled(ref Task registration)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
            registration = RegisterInstalledAsync();
    }

    private static async Task RegisterInstalledAsync()
    {
        // RegisterCertifiedAsync only registers local packages. Never call construction
        // paths that acquire a provider, prompt Windows Update or accept a path from a task.
        await ExecutionProviderCatalog.GetDefault().RegisterCertifiedAsync();
    }
}
