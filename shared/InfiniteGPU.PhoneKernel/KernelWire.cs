using System.Collections.Immutable;
using System.Text;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;

namespace InfiniteGPU.MobileProvider;

/// <summary>Device names are equality checks against locally constructed drivers, never library identifiers.</summary>
internal sealed record KernelEvidence(ExecutionTarget[] Targets, string? VulkanRenderer)
{
    internal static KernelEvidence For(KernelLimits limits, PhoneAcceleration? acceleration, string? renderer)
    {
        var targets = acceleration?.Granted(limits) ?? [];
        return new(targets, targets.Contains(new ExecutionTarget(Processor.Gpu, "Vulkan")) ? renderer : null);
    }

    internal void Validate(KernelLimits limits)
    {
        if (Targets.Length > 8 || Targets.Distinct().Count() != Targets.Length ||
            Targets.Any(t => t.Processor is not (Processor.Gpu or Processor.Npu) ||
                !limits.Permits(t.Processor) || t.Index < 0 || !IsLabel(t.Provider)) ||
            VulkanRenderer != null && (!Targets.Contains(new ExecutionTarget(Processor.Gpu, "Vulkan")) ||
                !IsLabel(VulkanRenderer))) throw new InvalidDataException();
    }

    private static bool IsLabel(string name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= KernelWire.LabelBytes && !name.Any(char.IsControl);
}

/// <summary>
/// Single request and reply, each on a fresh unidirectional pipe. All numbers are little endian.
/// The canonical program controls types, ranks and maximum lengths. A terminal
/// selection reports its one actual extent. The sender never supplies allocation sizes.
/// </summary>
internal static class KernelWire
{
    private const int Request = 0x024B4749;
    private const int Reply = 0x04524749;
    private const int Qualification = 0x01504749;
    private const int Measurements = 0x014D4749;
    internal const int LabelBytes = 256;
    private static readonly UTF8Encoding Text = new(false, true);

    internal static void Send(Stream pipe, Guid id, KernelCall call, KernelEvidence evidence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (id == Guid.Empty || call.Model.Length is <= 0 or > PortableRegionGraph.MaximumGraphBytes)
            throw new InvalidDataException();
        evidence.Validate(call.Limits);
        call.Validate(ct);
        using var writer = new BinaryWriter(pipe, Text, leaveOpen: true);
        writer.Write(Request);
        writer.Write(id.ToByteArray());
        writer.Write(call.RamBytes);
        writer.Write(call.TransferBytes);
        writer.Write(call.TensorBytes);
        writer.Write((byte)call.Limits.Threads);
        writer.Write((byte)((call.Limits.Gpu ? 1 : 0) | (call.Limits.Npu ? 2 : 0)));
        WriteEvidence(writer, evidence);
        writer.Write(call.Model.Length);
        writer.Write(call.Model);
        foreach (byte[] input in call.Inputs)
        {
            ct.ThrowIfCancellationRequested();
            writer.Write(input);
        }
    }

    private static void WriteEvidence(BinaryWriter writer, KernelEvidence evidence)
    {
        writer.Write((byte)evidence.Targets.Length);
        foreach (var target in evidence.Targets)
        {
            writer.Write((byte)target.Processor);
            writer.Write(target.Index);
            WriteLabel(writer, target.Provider);
        }
        WriteLabel(writer, evidence.VulkanRenderer ?? "");
    }

    internal static (KernelCall Call, KernelEvidence Evidence) Receive(Stream pipe, Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var reader = new BinaryReader(pipe, Text, leaveOpen: true);
        RequireHeader(reader, Request, id);
        long ram = reader.ReadInt64(), transfer = reader.ReadInt64(), tensors = reader.ReadInt64();
        byte threads = reader.ReadByte(), grants = reader.ReadByte();
        if (threads is < 1 or > 4 || threads > Environment.ProcessorCount || grants > 3 || ram is <= 0 or > (8L << 30) ||
            transfer is <= 0 or > (32L << 30) || tensors <= 0) throw new InvalidDataException();
        var limits = new KernelLimits(threads, (grants & 1) != 0, (grants & 2) != 0);
        var evidence = ReadEvidence(reader, limits);
        int length = reader.ReadInt32();
        if (length is <= 0 or > PortableRegionGraph.MaximumGraphBytes) throw new InvalidDataException();
        byte[] model = ReadBytes(pipe, length);
        var graph = PortableRegionGraph.Read(model, ct);
        PhoneKernel.RequireBudget(graph, ram, transfer, tensors, model.Length);
        var inputs = new byte[graph.InputCount][];
        for (int i = 0; i < inputs.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            inputs[i] = ReadBytes(pipe, graph.Values[i].Bytes);
        }
        RequireEnd(pipe);
        PhoneKernel.ValidateInputs(graph, inputs, ct);
        return (new(model, graph, inputs, limits, ram, transfer, tensors), evidence);
    }

    private static KernelEvidence ReadEvidence(BinaryReader reader, KernelLimits limits)
    {
        int count = reader.ReadByte();
        if (count > 8) throw new InvalidDataException();
        var targets = new ExecutionTarget[count];
        for (int i = 0; i < count; i++)
        {
            var processor = (Processor)reader.ReadByte();
            int index = reader.ReadInt32();
            targets[i] = new(processor, ReadLabel(reader), index);
        }
        string renderer = ReadLabel(reader);
        var evidence = new KernelEvidence(targets, renderer == "" ? null : renderer);
        evidence.Validate(limits);
        return evidence;
    }

    // No model, driver path or device input crosses during qualification. Only a fixed internal calibration may run.
    internal static void SendQualification(Stream pipe, Guid id, KernelEvidence evidence)
    {
        if (id == Guid.Empty || evidence.Targets.Length == 0) throw new InvalidDataException();
        evidence.Validate(new(1, true, true));
        using var writer = new BinaryWriter(pipe, Text, leaveOpen: true);
        writer.Write(Qualification);
        writer.Write(id.ToByteArray());
        WriteEvidence(writer, evidence);
    }

    internal static KernelEvidence ReceiveQualification(Stream pipe, Guid id)
    {
        using var reader = new BinaryReader(pipe, Text, leaveOpen: true);
        RequireHeader(reader, Qualification, id);
        var evidence = ReadEvidence(reader, new(1, true, true));
        if (evidence.Targets.Length == 0) throw new InvalidDataException();
        RequireEnd(pipe);
        return evidence;
    }

    internal static void SendMeasurements(Stream pipe, Guid id, double[] rates)
    {
        if (id == Guid.Empty || rates.Length is < 1 or > 8 || rates.Any(InvalidRate)) throw new InvalidDataException();
        using var writer = new BinaryWriter(pipe, Text, leaveOpen: true);
        writer.Write(Measurements);
        writer.Write(id.ToByteArray());
        writer.Write((byte)rates.Length);
        foreach (double rate in rates) writer.Write(rate);
    }

    internal static double[] ReceiveMeasurements(Stream pipe, Guid id, int expected)
    {
        using var reader = new BinaryReader(pipe, Text, leaveOpen: true);
        RequireHeader(reader, Measurements, id);
        if (expected is < 1 or > 8 || reader.ReadByte() != expected) throw new InvalidDataException();
        var rates = new double[expected];
        for (int i = 0; i < expected; i++)
        {
            rates[i] = reader.ReadDouble();
            if (InvalidRate(rates[i])) throw new InvalidDataException();
        }
        RequireEnd(pipe);
        return rates;
    }

    internal static bool InvalidRate(double rate) => !double.IsFinite(rate) || rate is < 0 or > 1_000_000;

    // Accelerator codes are one-based indexes into the authenticated, bounded local device list.
    // CPU codes distinguish the concrete engine. The client must independently bind the same graph.
    private static byte CpuCode(ExecutionTarget target) => target switch
    {
        (Processor.Cpu, "CPUExecutionProvider", 0) => 0,
        (Processor.Cpu, "ManagedCpu", 0) => 0x80,
        (Processor.Cpu, "ManagedCpu+ORT", 0) => 0x81,
        _ => throw new InvalidDataException("Unknown mobile CPU engine.")
    };

    internal static void Respond(Stream pipe, Guid id, KernelCall call, KernelEvidence evidence, RegionResult result,
        CancellationToken ct)
    {
        evidence.Validate(call.Limits);
        call.ValidateResult(result, ct);
        var attempt = result.Attempts[0];
        byte code = result.Target.Processor == Processor.Cpu ? CpuCode(result.Target) :
            Array.IndexOf(evidence.Targets, result.Target) is >= 0 and var index
                ? (byte)(index + 1) : throw new InvalidDataException();
        using var writer = new BinaryWriter(pipe, Text, leaveOpen: true);
        writer.Write(Reply);
        writer.Write(id.ToByteArray());
        writer.Write(code);
        writer.Write(result.Elapsed.Ticks);
        writer.Write(attempt.Compilation.Ticks);
        writer.Write(attempt.Execution.Ticks);
        for (int i = 0; i < result.Tensors.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (call.Region.Values[call.Region.Outputs[i]].VariableAxis is int axis)
                writer.Write(result.OutputDimensions[i][axis]);
            writer.Write(result.Tensors[i]);
        }
    }

    internal static RegionResult ReadResult(Stream pipe, Guid id, KernelCall call, KernelEvidence evidence, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var reader = new BinaryReader(pipe, Text, leaveOpen: true);
        RequireHeader(reader, Reply, id);
        evidence.Validate(call.Limits);
        byte code = reader.ReadByte();
        ExecutionTarget device;
        if (code >= 1 && code <= evidence.Targets.Length) device = evidence.Targets[code - 1];
        else
        {
            device = call.CpuTarget;
            if (code != CpuCode(device)) throw new InvalidDataException("Incorrect CPU engine.");
        }
        long ticks = reader.ReadInt64();
        long compilation = reader.ReadInt64(), execution = reader.ReadInt64();
        if (ticks < 0 || ticks > PhoneKernel.Deadline.Ticks ||
            compilation < 0 || compilation > PhoneKernel.Deadline.Ticks || execution < 0 || execution > ticks)
            throw new InvalidDataException();
        if (!call.Limits.Permits(device.Processor)) throw new InvalidDataException();
        var graph = call.Region;
        var tensors = new byte[graph.Outputs.Length][];
        var shapes = graph.HasVariableOutputs
            ? ImmutableArray.CreateBuilder<ImmutableArray<long>>(tensors.Length) : null;
        for (int i = 0; i < tensors.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var spec = graph.Values[graph.Outputs[i]];
            var shape = spec.Dimensions;
            if (spec.VariableAxis is int axis) shape = shape.SetItem(axis, reader.ReadInt64());
            shapes?.Add(shape);
            tensors[i] = ReadBytes(pipe, spec.CheckedBytes(spec.Type, shape.AsSpan()));
        }
        RequireEnd(pipe);
        var attempt = new RegionAttempt(0, graph.Steps.Length, graph.Phase, device, device, RegionOutcome.Executed,
            call.Inputs.Sum(v => v.LongLength), tensors.Sum(v => v.LongLength),
            TimeSpan.FromTicks(compilation), TimeSpan.FromTicks(execution));
        var result = new RegionResult([.. tensors], device, TimeSpan.FromTicks(ticks), [])
            { Attempts = [attempt], OutputDimensions = shapes?.MoveToImmutable() ?? [] };
        call.ValidateResult(result, ct);
        return result;
    }

    private static void WriteLabel(BinaryWriter writer, string value)
    {
        var bytes = Text.GetBytes(value);
        if (bytes.Length > LabelBytes) throw new InvalidDataException();
        writer.Write((ushort)bytes.Length);
        writer.Write(bytes);
    }

    private static string ReadLabel(BinaryReader reader)
    {
        int bytes = reader.ReadUInt16();
        if (bytes > LabelBytes) throw new InvalidDataException();
        return Text.GetString(ReadBytes(reader.BaseStream, bytes));
    }

    private static void RequireHeader(BinaryReader reader, int kind, Guid id)
    {
        if (reader.ReadInt32() != kind || id == Guid.Empty || new Guid(ReadBytes(reader.BaseStream, 16)) != id)
            throw new InvalidDataException();
    }

    private static byte[] ReadBytes(Stream source, int bytes)
    {
        byte[] buffer = GC.AllocateUninitializedArray<byte>(bytes);
        source.ReadExactly(buffer);
        return buffer;
    }

    private static void RequireEnd(Stream pipe)
    {
        if (pipe.ReadByte() != -1) throw new InvalidDataException();
    }
}
