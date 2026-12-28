using System.Diagnostics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.Onnx;
using Microsoft.ML.OnnxRuntime;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

internal sealed partial class ExecutionAdmission
{
    internal TensorRegion? ManagedProgram { get; }

    private static long VerifyPorts(TensorRegion program, IReadOnlyDictionary<string, TensorLayout> feeds)
    {
        long incoming = 0;
        for (int i = 0; i < program.InputCount; ++i)
        {
            var port = program.Values[i].PhysicalPort();
            if (!feeds.TryGetValue(RegionModel.Name(i), out var feed) || feed.ElementType != (int)port.Type ||
                !port.Dimensions.AsSpan().SequenceEqual(feed.Dimensions))
                throw new InvalidDataException("A region input does not match the admitted shape or type.");
            incoming = checked(incoming + port.Bytes);
        }
        return incoming;
    }

    private long VerifyManaged(TensorRegion program, IReadOnlyDictionary<string, TensorLayout> feeds)
    {
        long incoming = VerifyPorts(program, feeds), outgoing = 0;
        var limits = new TensorLayout[program.Outputs.Length];
        for (int i = 0; i < limits.Length; ++i)
        {
            var port = program.Values[program.Outputs[i]].PhysicalPort();
            limits[i] = new TensorLayout((int)port.Type, port.Dimensions.ToArray());
            outgoing = checked(outgoing + port.Bytes);
        }
        // The fixed-width IPC buffers overlap the kernel's private input copies and result views.
        long peak = checked(2L * _size + program.TensorBytes + incoming + outgoing);
        if (peak > _memoryBytes || incoming > _tensorBytes || outgoing > _tensorBytes) throw BudgetExceeded();
        Steps = program.Steps.Length;
        Operations = RegionWork.Estimate(program);
        TensorBytes = program.TensorBytes;
        _outputLimits = limits;
        return Peak = peak;
    }

    internal OnnxInferenceResult ExecuteManaged(IReadOnlyList<NamedOnnxValue> inputs, RegionPhase phase,
        CancellationToken token)
    {
        var program = ManagedProgram ?? throw InvalidResult();
        RequirePhase(phase);
        long peak = Verify(inputs, token);
        var ports = inputs.ToDictionary(input => input.Name, StringComparer.Ordinal);
        var buffers = new byte[program.InputCount][];
        for (int i = 0; i < buffers.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            buffers[i] = CheckedRegion.Buffer(ports[RegionModel.Name(i)]).ToArray();
        }
        long start = Stopwatch.GetTimestamp();
        var result = RegionRuntime.ManagedOnly.Execute(program, buffers, new(Processor.Cpu, false), token);
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        if (result.ObservedTarget != new ExecutionTarget(Processor.Cpu, "ManagedCpu") ||
            result.Tensors.Length != program.Outputs.Length) throw InvalidResult();
        var outputs = new OnnxInferenceOutput[result.Tensors.Length];
        for (int i = 0; i < outputs.Length; ++i)
        {
            token.ThrowIfCancellationRequested();
            int id = program.Outputs[i];
            var port = program.Values[id].PhysicalPort();
            var bytes = result.Tensors[i];
            if (port.Bytes != bytes.Length) throw InvalidResult();
            (string type, object values) = port.Type switch
            {
                ScalarType.Float32 => ("float32", (object)MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).ToArray()),
                ScalarType.Int64 => ("int64", MemoryMarshal.Cast<byte, long>(bytes.AsSpan()).ToArray()),
                ScalarType.Int32 => ("int32", MemoryMarshal.Cast<byte, int>(bytes.AsSpan()).ToArray()),
                ScalarType.Int8 => ("int8", MemoryMarshal.Cast<byte, sbyte>(bytes.AsSpan()).ToArray()),
                ScalarType.UInt8 => ("uint8", bytes),
                ScalarType.Bool when !bytes.AsSpan().ContainsAnyExcept((byte)0, (byte)1) =>
                    ("bool", MemoryMarshal.Cast<byte, bool>(bytes.AsSpan()).ToArray()),
                _ => throw InvalidResult()
            };
            outputs[i] = new(RegionModel.Name(id), type, port.Dimensions.Select(n => checked((int)n)).ToArray(), values);
        }
        VerifyOutputs(outputs);
        return new(outputs)
        {
            Attempts = result.Attempts, Device = "cpu", ComputeSeconds = elapsed.TotalSeconds, WorkingBytes = peak
        };
    }
}
