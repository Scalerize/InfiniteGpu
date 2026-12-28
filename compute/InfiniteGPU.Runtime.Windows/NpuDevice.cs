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
    internal bool QuantizedVerified { get; init; }

    private static readonly CatalogRegistration Registration = new(RegisterAsync, TimeProvider.System);

    static partial void RegisterInstalled(ref Task registration);

    private static Task RegisterAsync()
    {
        Task registration = Task.CompletedTask;
        RegisterInstalled(ref registration);
        return registration;
    }

    // One catalog call at a time. A caller abandoning discovery must not cancel registration
    // for other consumers. Retry on later inventory refreshes, including a catalog that was
    // empty before a provider was installed. Never enumerate while registration is pending.
    internal sealed class CatalogRegistration(Func<Task> register, TimeProvider clock)
    {
        private readonly object _gate = new();
        private Task? _active;
        private long _lastCompletion;
        private TimeSpan _retry;

        internal async Task<bool> WaitAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Task shared;
            lock (_gate)
            {
                if (_active == null || _active.IsCompleted && clock.GetElapsedTime(_lastCompletion) >= _retry)
                    _active = Task.Run(RegisterOnceAsync);
                shared = _active;
            }
            try
            {
                await shared.WaitAsync(TimeSpan.FromSeconds(5), clock, ct).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException) { return false; }
        }

        private async Task RegisterOnceAsync()
        {
            var retry = TimeSpan.FromMinutes(1);
            try
            {
                await register().ConfigureAwait(false);
                retry = TimeSpan.FromMinutes(15);
            }
            catch (Exception ex) when (IsUnavailable(ex) || ex is TimeoutException or OperationCanceledException)
            {
                // Enumeration can still find a provider already present in ORT.
            }
            finally
            {
                lock (_gate)
                {
                    _lastCompletion = clock.GetTimestamp();
                    _retry = retry;
                }
            }
        }
    }

    internal static async Task<NpuDevice?> FindAsync(CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            if (!await Registration.WaitAsync(ct).ConfigureAwait(false)) return null;
            var candidates = new List<NpuDevice>();
            foreach (var device in OrtEnv.Instance().GetEpDevices())
            {
                ct.ThrowIfCancellationRequested();
                var hardware = device.HardwareDevice;
                if (!Allowed(device.EpName, hardware.Type, hardware.VendorId)) continue;
                string vendor = WindowsAdapter.Vendor(hardware.VendorId) ?? hardware.Vendor;
                if (string.IsNullOrWhiteSpace(vendor)) continue;
                var info = new NpuInfosDto($"{vendor} NPU", device.EpName, vendor, null);
                candidates.Add(new(info, hardware.VendorId, hardware.DeviceId));
            }
            return Pick(candidates, static (device, quantized, token) => device.Measure(quantized, token), ct);
        }
        catch (Exception error) when (IsUnavailable(error)) { return null; }
    }

    // A provider that can compile QDQ may reject the floating graph and vice versa.
    // Rank by the measured FP32 rate and use QDQ as a tie-breaker, never as a float rate.
    internal static NpuDevice? Pick(IEnumerable<NpuDevice> candidates,
        Func<NpuDevice, bool, CancellationToken, double?> measure, CancellationToken ct)
    {
        NpuDevice? best = null;
        foreach (var device in candidates.DistinctBy(d => (d.Info.Provider, d.VendorId, d.DeviceId)))
        {
            ct.ThrowIfCancellationRequested();
            if (!Allowed(device.Info.Provider, OrtHardwareDeviceType.NPU, device.VendorId)) continue;
            var fp32 = TryMeasure(false);
            bool quantized = TryMeasure(true).HasValue;
            if (fp32 == null && !quantized) continue;
            if (best == null || fp32.GetValueOrDefault() > best.Info.Gflops.GetValueOrDefault() ||
                fp32 == best.Info.Gflops && quantized && !best.QuantizedVerified)
                best = device with { Info = device.Info with { Gflops = fp32 }, QuantizedVerified = quantized };

            double? TryMeasure(bool qdq)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var value = measure(device, qdq, ct);
                    return value is > 0 and < double.PositiveInfinity ? value : null;
                }
                catch (Exception error) when (IsUnavailable(error)) { return null; }
            }
        }
        ct.ThrowIfCancellationRequested();
        return best;
    }

    internal static bool Allowed(string provider, OrtHardwareDeviceType type, uint vendorId) =>
        type == OrtHardwareDeviceType.NPU && vendorId is not (0 or 0x1414) &&
        provider is "OpenVINOExecutionProvider" or "QNNExecutionProvider" or "VitisAIExecutionProvider";

    private bool Matches(OrtEpDevice? candidate) =>
        candidate != null && candidate.EpName == Info.Provider && candidate.HardwareDevice is { } hardware &&
        Allowed(candidate.EpName, hardware.Type, hardware.VendorId) &&
        hardware.VendorId == VendorId && hardware.DeviceId == DeviceId;

    internal bool IsPresent() => Resolve() != null;

    internal OrtEpDevice? Resolve()
    {
        try { return OrtEnv.Instance().GetEpDevices().FirstOrDefault(Matches); }
        catch (Exception error) when (IsUnavailable(error)) { return null; }
    }

    // The host performed the readiness probe. Resolve the same certified provider and
    // device in the worker's ORT environment without choosing a different accelerator.
    internal async Task ReopenAsync()
    {
        if (!Allowed(Info.Provider, OrtHardwareDeviceType.NPU, VendorId) ||
            !await Registration.WaitAsync(CancellationToken.None).ConfigureAwait(false) || !IsPresent())
            throw new NotSupportedException("The selected NPU is not available in the worker.");
    }

    internal NpuDevice? Recheck(CancellationToken ct) =>
        Pick([this], static (device, quantized, token) => device.Measure(quantized, token), ct);

    private double? Measure(bool quantized, CancellationToken ct)
    {
        using var session = CreateSession(NpuCalibration.Model(quantized), strict: true);
        return HasPlacement(session) ? NpuCalibration.Run(session, quantized, ct) : null;
    }

    internal InferenceSession CreateSession(byte[] model, bool strict)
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
            InferenceDevices.ApplyPlacementPolicy(options, strict);
            options.AppendExecutionProvider(env, new[] { device }, new Dictionary<string, string>());
            return new InferenceSession(model, options);
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            throw new NotSupportedException("The selected NPU could not load this ONNX graph.", error);
        }
    }

    // Verify the identity of the selected EP before feeding the graph. The strict
    // session option separately prevents CPU partitions in the graph interior.
    internal bool HasPlacement(InferenceSession session)
    {
        try { return session.GetEpDeviceForInputs().Any(Matches); }
        catch (Exception error) when (IsUnavailable(error)) { return false; }
    }

    private static bool IsUnavailable(Exception error) => InferenceDevices.IsDeviceError(error) ||
        error is TypeInitializationException or TypeLoadException or ArgumentException or InvalidOperationException or
        COMException or IOException or UnauthorizedAccessException or MissingMethodException or System.Security.SecurityException;
}
