using System;
using System.IO;
using System.Text;
using InfiniteGPU.Desktop.Services.Inference;

namespace InfiniteGPU.Desktop.Services.Isolation;

internal enum WorkerStatus : byte
{
    Ready = 1, Result, InvalidModel, UnsupportedModel, Budget, UnavailableDevice, Execution, InvalidTensor, IsolationFailed, Isolated,
    ChangeRuntime
}

internal sealed class RuntimeChangeException : InvalidOperationException { }

internal enum DeviceKind : byte { Cpu, Gpu, Npu }

/// <summary>Identifiers come exclusively from the local inventory, never the task or a model.</summary>
internal readonly record struct WorkerDevice(DeviceKind Kind, bool Required = false, int Index = -1,
    long Luid = 0, uint Vendor = 0, uint Hardware = 0, string? Provider = null, int Threads = 2)
{
    internal static readonly WorkerDevice Cpu = new(DeviceKind.Cpu);
}

internal readonly record struct InferenceBudget(long GraphBytes, int TensorBytes, long ProcessBytes);

internal static class InferenceProtocol
{
    private const uint Magic = 0x324e4749; // IGN2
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
        if (device.Kind switch
        {
            DeviceKind.Cpu => device.Required,
            DeviceKind.Gpu => device.Index is < 0 or > 63 || device.Luid == 0 || device.Vendor is 0 or 0x1414,
            DeviceKind.Npu => string.IsNullOrEmpty(device.Provider) || device.Vendor is 0 or 0x1414,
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
