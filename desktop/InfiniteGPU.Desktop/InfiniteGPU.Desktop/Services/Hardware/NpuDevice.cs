using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.ML.OnnxRuntime;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.Desktop.Services;

/// <summary>Re-resolve the exact measured NPU from ORT. Never keep borrowed handles across driver changes.</summary>
internal sealed partial record NpuDevice(NpuInfosDto Info, uint VendorId, uint DeviceId)
{
    private static readonly Lazy<Task> Registration = new(RegisterAsync);
    static partial void RegisterInstalled(ref Task registration);

    private static async Task RegisterAsync()
    {
        try
        {
            Task registration = Task.CompletedTask;
            RegisterInstalled(ref registration);
            await registration.ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUnavailable(ex)) { /* Pre-registered local EPs may still work. */ }
    }

    internal static async Task<NpuDevice?> FindAsync()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            await Registration.Value.ConfigureAwait(false);
            foreach (var device in OrtEnv.Instance().GetEpDevices())
            {
                var hardware = device.HardwareDevice;
                if (!Allowed(device.EpName, hardware.Type, hardware.VendorId)) continue;
                string vendor = WindowsAdapter.Vendor(hardware.VendorId) ?? hardware.Vendor;
                if (string.IsNullOrWhiteSpace(vendor)) continue;
                var info = new NpuInfosDto($"{vendor} NPU", device.EpName, vendor, null);
                var candidate = new NpuDevice(info, hardware.VendorId, hardware.DeviceId);
                if (candidate.Recheck(CancellationToken.None) is { } verified) return verified;
            }
        }
        catch (Exception error) when (IsUnavailable(error)) { }
        return null;
    }

    internal static bool Allowed(string provider, OrtHardwareDeviceType type, uint vendorId) =>
        type == OrtHardwareDeviceType.NPU && vendorId is not (0 or 0x1414) &&
        provider is "OpenVINOExecutionProvider" or "QNNExecutionProvider" or "VitisAIExecutionProvider";

    private bool Matches(OrtEpDevice? candidate) =>
        candidate != null && candidate.EpName == Info.Provider &&
        candidate.HardwareDevice is { Type: OrtHardwareDeviceType.NPU } hardware &&
        hardware.VendorId == VendorId && hardware.DeviceId == DeviceId;

    internal bool IsPresent()
    {
        try { return OrtEnv.Instance().GetEpDevices().Any(Matches); }
        catch (Exception error) when (IsUnavailable(error)) { return false; }
    }

    // The host performed the readiness probe. Resolve the same certified provider and
    // device in the worker's ORT environment without choosing a different accelerator.
    internal async Task ReopenAsync()
    {
        await Registration.Value.ConfigureAwait(false);
        if (!Allowed(Info.Provider, OrtHardwareDeviceType.NPU, VendorId) || !IsPresent())
            throw new NotSupportedException("The selected NPU is not available in the worker.");
    }

    internal NpuDevice? Recheck(CancellationToken ct)
    {
        // Some HTPs accept only quantized operators. Advertise a verified INT8
        // device without inventing a float throughput for it.
        foreach (bool quantized in new[] { false, true })
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var session = CreateSession(NpuCalibration.Model(quantized), strict: true);
                if (NpuCalibration.Run(session, quantized, ct) is not { } measured || !HasPlacement(session)) continue;
                return this with { Info = Info with { Gflops = quantized ? null : measured } };
            }
            catch (Exception error) when (IsUnavailable(error)) { }
        }
        return null;
    }

    internal InferenceSession CreateSession(byte[] model, bool strict = false)
    {
        try
        {
            var env = OrtEnv.Instance();
            var device = env.GetEpDevices().FirstOrDefault(Matches)
                ?? throw new NotSupportedException("The selected NPU is unavailable.");
            using var options = new SessionOptions
            {
                LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
                ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
                EnableMemoryPattern = false,
                GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_BASIC
            };
            // In normal runs ORT assigns unsupported nodes to the CPU. The readiness
            // probe deliberately forbids that fallback, so a CPU-only device cannot pass.
            if (strict) options.AddSessionConfigEntry("session.disable_cpu_ep_fallback", "1");
            options.AppendExecutionProvider(env, new[] { device }, new Dictionary<string, string>());
            return new InferenceSession(model, options);
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            throw new NotSupportedException("The selected NPU could not load this ONNX graph.", error);
        }
    }

    // Called after a successful Run. If no graph input can be tied to the measured
    // EP and NPU, account for this run as CPU, even if an internal subgraph ran there.
    internal bool HasPlacement(InferenceSession session)
    {
        try { return session.GetEpDeviceForInputs().Any(Matches); }
        catch (Exception error) when (IsUnavailable(error)) { return false; }
    }

    private static bool IsUnavailable(Exception error) => InferenceDevices.IsDeviceError(error) ||
        error is TypeInitializationException or TypeLoadException or ArgumentException or InvalidOperationException or
        COMException or IOException or UnauthorizedAccessException or MissingMethodException or System.Security.SecurityException;
}
