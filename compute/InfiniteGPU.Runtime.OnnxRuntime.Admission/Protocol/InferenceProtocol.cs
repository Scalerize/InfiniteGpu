using System;
using System.IO;
using System.Text;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Desktop.Services.Isolation;

internal enum WorkerStatus : byte
{
    Ready = 1, Result, InvalidModel, UnsupportedModel, Budget, UnavailableDevice, Execution, InvalidTensor, IsolationFailed, Isolated,
    ChangeRuntime
}

internal sealed class RuntimeChangeException : InvalidOperationException { }

internal enum DeviceKind : byte { Cpu, Gpu, Npu, Automatic }

internal sealed record AutomaticRates(double Cpu, double Gpu, double Npu, uint NpuVendor = 0,
    OnnxTimingsDto? Measurements = null)
{
    // FP32 GFLOP/s measured locally. A quantized-only NPU has no FP32 rate.
    internal bool Valid => Cpu > 0 && Gpu >= 0 && Npu >= 0 && (Gpu > 0 || Npu > 0) &&
        double.IsFinite(Cpu) && double.IsFinite(Gpu) && double.IsFinite(Npu) && Measurements?.Valid != false;
}

/// <summary>Timings of a resident session are local to the exact graph, device and input layout.</summary>
internal readonly record struct ResidentExecution(DeviceKind Kind, double Seconds, bool Repeated)
{
    internal ResidentExecution Observe(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0) return this;
        return new(Kind, Seconds > 0 ? (Seconds + seconds) * .5 : seconds, Seconds > 0);
    }
}

/// <summary>Identifiers come exclusively from the local inventory, never the task or a model.</summary>
internal readonly record struct WorkerDevice(DeviceKind Kind, bool Required = false, int Index = -1,
    long Luid = 0, uint Vendor = 0, uint Hardware = 0, string? Provider = null, int Threads = 2,
    AutomaticRates? Rates = null)
{
    internal static readonly WorkerDevice Cpu = new(DeviceKind.Cpu);

    // Local launch decision only. No wire field, task or model can grant a process capability.
    internal bool QueryNpuPackages { get; init; }

    // Only the local provider may attach numerical qualification for the leased phase.
    internal RegionPhase Phase { get; init; }
    internal OnnxTimingsDto? PhaseTimings { get; init; }
    internal bool TrainingAccelerator => Phase != RegionPhase.Inference && Kind is DeviceKind.Gpu or DeviceKind.Npu;

    internal bool ValidPhase => Phase switch
    {
        RegionPhase.Inference => PhaseTimings == null,
        RegionPhase.Forward or RegionPhase.Backward when Kind == DeviceKind.Cpu => PhaseTimings == null,
        RegionPhase.Forward or RegionPhase.Backward when TrainingAccelerator && Required =>
            PhaseTimings is { } phases && new TrainingRegionTimingsDto(phases, null).Valid &&
            (Kind == DeviceKind.Gpu ? phases.Gpu.Length : phases.Npu.Length) != 0,
        _ => false
    };

    internal bool Covers(Fp32Workload workload) =>
        TrainingAccelerator && Required && new TrainingRegionTimingsDto(
            Phase == RegionPhase.Forward ? PhaseTimings : null,
            Phase == RegionPhase.Backward ? PhaseTimings : null).Covers(
                Phase == RegionPhase.Forward ? "forward" : "backward",
                Kind == DeviceKind.Gpu ? "gpu" : "npu", workload);

    internal bool HasNpuCandidate => Kind == DeviceKind.Npu || Kind == DeviceKind.Automatic && Rates?.Npu > 0;

    internal ExecutionTarget Target(Processor processor) => processor switch
    {
        Processor.Cpu => new(processor, "CPUExecutionProvider"),
        Processor.Gpu => new(processor, "DmlExecutionProvider", Index),
        Processor.Npu => new(processor, Provider ?? "NPU"),
        Processor.Unverified => RegionAttempt.Unknown,
        _ => throw InferenceProtocol.Invalid()
    };

    internal bool Accepts(DeviceKind result) => Kind == DeviceKind.Automatic ? result switch
    {
        DeviceKind.Cpu => true,
        DeviceKind.Gpu => Rates?.Gpu > 0,
        DeviceKind.Npu => Rates?.Npu > 0,
        _ => false
    } : result == Kind || !Required && result == DeviceKind.Cpu;

    internal WorkerDevice Select(double operations, double bytes, int steps, bool gpuFailed, bool npuFailed,
        Fp32Workload workload = default, ResidentExecution? resident = null)
    {
        if (Kind != DeviceKind.Automatic) return this;
        var cpu = Cpu with { Threads = Threads };
        if (Rates is not { Valid: true } rates || operations <= 0 || !double.IsFinite(operations) ||
            bytes <= 0 || !double.IsFinite(bytes) || steps <= 0) return cpu;

        var timings = rates.Measurements;
        double best = Cost(DeviceKind.Cpu, timings?.Cpu, rates.Cpu, steps * .00002);
        var selected = cpu;
        if (!gpuFailed && rates.Gpu > 0)
        {
            double gpu = Cost(DeviceKind.Gpu, timings?.Gpu, rates.Gpu, .005 + steps * .0002);
            if (gpu < best)
            {
                best = gpu;
                selected = new(DeviceKind.Gpu, true, Index, Luid, Vendor, Threads: Threads);
            }
        }
        if (!npuFailed && rates.Npu > 0 &&
            Cost(DeviceKind.Npu, timings?.Npu, rates.Npu, .025 + steps * .00035) < best)
            selected = new(DeviceKind.Npu, true, Vendor: rates.NpuVendor, Hardware: Hardware,
                Provider: Provider, Threads: Threads);
        return selected;

        double Cost(DeviceKind kind, KernelTiming[]? samples, double throughput, double setup)
        {
            bool accelerator = kind != DeviceKind.Cpu;
            bool retained = resident?.Kind == kind;
            double prior = RegionCalibration.EstimateSeconds(workload, samples, operations, bytes,
                throughput * 1e9, setup, accelerator ? bytes / 10e9 : 0, accelerator, compiled: retained);
            // Compilation, pinning and output copies are timed separately. Never let a cached
            // measurement override a failed probe, the active permissions or a failed device.
            if (retained && double.IsFinite(prior) && resident is { Seconds: > 0 } observed &&
                double.IsFinite(observed.Seconds))
                return observed.Repeated ? observed.Seconds : .5 * (prior + observed.Seconds);
            return prior;
        }
    }
}

internal readonly record struct InferenceBudget(long GraphBytes, int TensorBytes, long ProcessBytes);

internal static class InferenceProtocol
{
    private const uint Magic = 0x354e4749; // IGN5
    internal const byte Execute = 1;
    internal const byte ReplaceModel = 2;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static void WriteStartup(BinaryWriter writer, WorkerDevice device, InferenceBudget budget, byte[] model)
    {
        writer.Write(Magic);
        writer.Write((byte)device.Kind);
        writer.Write(device.Required);
        writer.Write(device.Index);
        writer.Write(device.Luid);
        writer.Write(device.Vendor);
        writer.Write(device.Hardware);
        WriteText(writer, device.Provider ?? string.Empty);
        writer.Write(device.Threads);
        if (device.Kind == DeviceKind.Automatic)
        {
            var rates = device.Rates ?? throw Invalid();
            writer.Write(rates.Cpu);
            writer.Write(rates.Gpu);
            writer.Write(rates.Npu);
            writer.Write(rates.NpuVendor);
            InferenceTimings.Write(writer, rates.Measurements);
        }
        writer.Write((byte)device.Phase);
        if (device.TrainingAccelerator) InferenceTimings.Write(writer, device.PhaseTimings);
        writer.Write(budget.GraphBytes);
        writer.Write(budget.TensorBytes);
        writer.Write(model.Length);
        InferenceTensorsPipe.WriteChunks(writer, model);
        writer.Flush();
    }

    internal static (WorkerDevice Device, long GraphBytes, int TensorBytes, byte[] Model) ReadStartup(
        BinaryReader reader, Func<long> processLimit)
    {
        if (reader.ReadUInt32() != Magic) throw Invalid();
        var device = new WorkerDevice((DeviceKind)reader.ReadByte(), reader.ReadBoolean(), reader.ReadInt32(),
            reader.ReadInt64(), reader.ReadUInt32(), reader.ReadUInt32(), ReadText(reader, 128), reader.ReadInt32());
        if (device.Threads is < 1 or > 1024) throw Invalid();
        if (device.Kind == DeviceKind.Automatic)
            device = device with
            {
                Rates = new(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble(), reader.ReadUInt32(),
                    InferenceTimings.Read(reader))
            };
        device = device with { Phase = (RegionPhase)reader.ReadByte() };
        if (device.TrainingAccelerator)
            device = device with { PhaseTimings = InferenceTimings.Read(reader) };
        if (!device.ValidPhase) throw Invalid();
        if (device.Kind switch
        {
            DeviceKind.Cpu => device.Required,
            DeviceKind.Gpu => device.Index is < 0 or > 63 || device.Luid == 0 || device.Vendor is 0 or 0x1414,
            DeviceKind.Npu => string.IsNullOrEmpty(device.Provider) || device.Vendor is 0 or 0x1414,
            DeviceKind.Automatic => device.Required || device.Rates is not { Valid: true } rates ||
                rates.Gpu > 0 && (device.Index is < 0 or > 63 || device.Luid == 0 || device.Vendor is 0 or 0x1414) ||
                rates.Npu > 0 && (string.IsNullOrEmpty(device.Provider) || rates.NpuVendor is 0 or 0x1414),
            _ => true
        }) throw Invalid();
        long graphBytes = reader.ReadInt64();
        int tensorBytes = reader.ReadInt32(), modelBytes = reader.ReadInt32();
        if (graphBytes <= 0 || graphBytes > processLimit() || tensorBytes < 1 || tensorBytes > graphBytes ||
            modelBytes < 1 || modelBytes > Array.MaxLength || modelBytes * 2L > graphBytes) throw Invalid();
        var model = GC.AllocateUninitializedArray<byte>(modelBytes);
        reader.BaseStream.ReadExactly(model);
        return (device, graphBytes, tensorBytes, model);
    }

    internal static void Expect(BinaryReader reader, WorkerStatus expected)
    {
        var status = (WorkerStatus)reader.ReadByte();
        if (status == expected) return;
        throw status switch
        {
            WorkerStatus.ChangeRuntime when expected == WorkerStatus.Ready => new RuntimeChangeException(),
            WorkerStatus.InvalidModel => new InvalidDataException("Malformed ONNX graph or inconsistent dimensions."),
            WorkerStatus.UnsupportedModel => new NotSupportedException(
                "Unsupported ONNX operator, unresolved shape or external data. Export a self-contained inference model with fixed or inferable dimensions."),
            WorkerStatus.Budget => new InsufficientMemoryException(
                "The ONNX stage exceeds its memory allocation. Reduce the batch or increase the number of stages."),
            WorkerStatus.UnavailableDevice => new NotSupportedException("The graph could not be verified on the reserved accelerator."),
            WorkerStatus.Execution => new InvalidOperationException("The isolated ONNX runtime could not execute this graph."),
            WorkerStatus.InvalidTensor => new InvalidDataException("Invalid input or output tensor in the isolated ONNX runtime."),
            WorkerStatus.IsolationFailed => new InvalidOperationException(
                "The ONNX runtime could not verify its Windows AppContainer or memory restrictions."),
            _ => Invalid()
        };
    }

    internal static void WriteText(BinaryWriter writer, string value)
    {
        if (value.Length > OnnxEnvelope.MaxNameBytes || value.Contains('\0')) throw Invalid();
        byte[] bytes = Utf8.GetBytes(value);
        if (bytes.Length > OnnxEnvelope.MaxNameBytes) throw Invalid();
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    internal static string ReadText(BinaryReader reader, int max = OnnxEnvelope.MaxNameBytes)
    {
        int length = reader.ReadInt32();
        if (length < 0 || length > max) throw Invalid();
        Span<byte> data = stackalloc byte[length];
        reader.BaseStream.ReadExactly(data);
        if (data.Contains((byte)0)) throw Invalid();
        return Utf8.GetString(data);
    }

    internal static InvalidDataException Invalid() => new("Malformed ONNX worker response.");
}
