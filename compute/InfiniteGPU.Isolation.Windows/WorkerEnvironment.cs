using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Build a minimal environment for a compute worker, including only validated local training overrides.</summary>
internal static class WorkerEnvironment
{
    internal static void Configure(ProcessStartInfo start, bool training)
    {
        var block = start.Environment;
        block.Clear();
        block["DOTNET_EnableDiagnostics"] = "0";
        // Must be present in the native environment before loading ONNX Runtime.
        block["ORT_DISABLE_TELEMETRY"] = "1";
        string temporary = Path.GetTempPath();
        if (OperatingSystem.IsWindows())
        {
            // AppContainer replaces both paths with its own writable temporary directory.
            block["TMP"] = block["TEMP"] = temporary;
            block["SystemRoot"] = block["WINDIR"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            block["ProgramFiles"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            block["ProgramFiles(x86)"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        }
        else
        {
            block["TMPDIR"] = temporary;
            // Portable training tests can be run with a private .NET runtime.
            foreach (var name in new[] { "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_X86", "DOTNET_ROOT_ARM64" })
                if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } path && Path.IsPathFullyQualified(path))
                    block[name] = path;
        }

        if (!training) return;
        AddSetting("IntraOpThreads", 1, 256);
        AddSetting("MaxTensors", 2, 4096);
        AddSetting("MaxBatchBytes", 1, Array.MaxLength);
        AddSetting("MaxJobMinutes", 1, 10080);

        void AddSetting(string setting, int minimum, int maximum)
        {
            string key = "INFINITEGPU_Training__" + setting;
            if (Environment.GetEnvironmentVariable(key) is not { Length: > 0 } text) return;
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value) ||
                value < minimum || value > maximum)
                throw new InvalidOperationException($"Invalid local training setting {setting}.");
            block[key] = value.ToString(CultureInfo.InvariantCulture);
        }
    }
}
