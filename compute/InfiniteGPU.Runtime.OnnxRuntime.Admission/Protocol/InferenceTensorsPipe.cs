using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using InfiniteGPU.Runtime.OnnxRuntime.Admission;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using static InfiniteGPU.Desktop.Services.Isolation.InferenceProtocol;

namespace InfiniteGPU.Desktop.Services.Isolation;

/// <summary>Fixed-width, checked, column-free tensor frames. Never deserialize general objects from the worker.</summary>
internal static class InferenceTensorsPipe
{
    internal static int WriteInputs(BinaryWriter writer, IReadOnlyList<NamedOnnxValue> inputs, int budget)
    {
        int initial = budget;
        writer.Write(Execute);
        writer.Write(Count(inputs.Count));
        foreach (var input in inputs)
        {
            switch (input.Value)
            {
                case DenseTensor<float> t: Send(input.Name, 1, t); break;
                case DenseTensor<byte> t: Send(input.Name, 2, t); break;
                case DenseTensor<sbyte> t: Send(input.Name, 3, t); break;
                case DenseTensor<ushort> t: Send(input.Name, 4, t); break;
                case DenseTensor<short> t: Send(input.Name, 5, t); break;
                case DenseTensor<int> t: Send(input.Name, 6, t); break;
                case DenseTensor<long> t: Send(input.Name, 7, t); break;
                case DenseTensor<bool> t: Send(input.Name, 9, t); break;
                case DenseTensor<Float16> t: Send(input.Name, 10, t); break;
                case DenseTensor<double> t: Send(input.Name, 11, t); break;
                case DenseTensor<uint> t: Send(input.Name, 12, t); break;
                case DenseTensor<ulong> t: Send(input.Name, 13, t); break;
                case DenseTensor<BFloat16> t: Send(input.Name, 16, t); break;
                default: throw Invalid();
            }
        }
        writer.Flush();
        return initial - budget;

        void Send<T>(string name, int type, DenseTensor<T> tensor) where T : unmanaged
        {
            if (tensor.IsReversedStride) throw Invalid();
            Write(writer, name, type, tensor.Dimensions.ToArray(), MemoryMarshal.AsBytes(tensor.Buffer.Span), ref budget);
        }
    }

    internal static NamedOnnxValue[] ReadInputs(BinaryReader reader, int budget)
    {
        var inputs = new NamedOnnxValue[Count(reader.ReadInt32())];
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < inputs.Length; ++i)
            inputs[i] = (NamedOnnxValue)Read(reader, true, names, ref budget);
        return inputs;
    }

    internal static void WriteResult(BinaryWriter writer, OnnxInferenceResult result, int budget)
    {
        writer.Write((byte)WorkerStatus.Result);
        writer.Write((byte)(result.Device switch
        {
            "cpu" => DeviceKind.Cpu, "gpu" => DeviceKind.Gpu, "npu" => DeviceKind.Npu, _ => throw Invalid()
        }));
        writer.Write(result.ComputeSeconds);
        writer.Write(result.AcceleratorBytes);
        InferenceReceipt.Write(writer, result.Attempts);
        writer.Write(Count(result.Outputs.Count));
        foreach (var output in result.Outputs)
        {
            var bytes = TensorCodec.Raw(output.Data!, out int type);
            Write(writer, output.Name, type, output.Dimensions!, bytes, ref budget);
        }
        writer.Flush();
    }

    internal static OnnxInferenceResult ReadResult(BinaryReader reader, WorkerDevice request, int budget,
        int inputBytes = 0)
    {
        Expect(reader, WorkerStatus.Result);
        var actual = (DeviceKind)reader.ReadByte();
        if (!request.Accepts(actual)) throw Invalid();
        double seconds = reader.ReadDouble();
        long acceleratorBytes = reader.ReadInt64();
        if (!double.IsFinite(seconds) || seconds < 0 || acceleratorBytes < 0) throw Invalid();
        if (inputBytes < 0 || inputBytes > budget) throw Invalid();
        var attempts = InferenceReceipt.Read(reader, request, actual);
        int initial = budget;
        var outputs = new OnnxInferenceOutput[Count(reader.ReadInt32())];
        if (outputs.Length == 0) throw Invalid();
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < outputs.Length; ++i)
            outputs[i] = (OnnxInferenceOutput)Read(reader, false, names, ref budget);
        attempts[^1] = attempts[^1] with { InputBytes = inputBytes, OutputBytes = initial - budget };
        return new(outputs)
        {
            Attempts = Array.AsReadOnly(attempts),
            ComputeSeconds = seconds, AcceleratorBytes = acceleratorBytes,
            Device = actual switch
            {
                DeviceKind.Cpu => "cpu", DeviceKind.Gpu => "gpu", DeviceKind.Npu => "npu", _ => throw Invalid()
            }
        };
    }

    private static int Count(int count) => count is >= 0 and <= OnnxEnvelope.MaxEndpoints ? count : throw Invalid();

    private static void Write(BinaryWriter writer, string name, int type, int[] shape, ReadOnlySpan<byte> bytes, ref int remaining)
    {
        if (bytes.Length > remaining || string.IsNullOrWhiteSpace(name)) throw Invalid();
        TensorCodec.Validate(type, shape, bytes.Length);
        remaining -= bytes.Length;
        WriteText(writer, name);
        writer.Write(type);
        writer.Write(shape.Length);
        foreach (int d in shape) writer.Write(d);
        writer.Write(bytes.Length);
        WriteChunks(writer, bytes);
    }

    internal static void WriteChunks(BinaryWriter writer, ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            int length = Math.Min(bytes.Length, 128 * 1024);
            writer.Write(bytes[..length]);
            bytes = bytes[length..];
        }
    }

    private static object Read(BinaryReader reader, bool input, HashSet<string> names, ref int remaining)
    {
        string name = ReadText(reader);
        int type = reader.ReadInt32(), rank = reader.ReadInt32();
        if (string.IsNullOrWhiteSpace(name) || !names.Add(name) || rank is < 0 or > TensorLayout.MaxRank)
            throw Invalid();
        var dimensions = new int[rank];
        for (int i = 0; i < rank; ++i) dimensions[i] = reader.ReadInt32();
        int length = reader.ReadInt32();
        if (length < 0 || length > remaining) throw Invalid();
        TensorCodec.Validate(type, dimensions, length);
        remaining -= length;
        int count = TensorCodec.Count(dimensions);
        return type switch
        {
            1 => Get<float>("float32"), 2 => Get<byte>("uint8"), 3 => Get<sbyte>("int8"),
            4 => Get<ushort>("uint16"), 5 => Get<short>("int16"), 6 => Get<int>("int32"),
            7 => Get<long>("int64"), 9 => Get<bool>("bool"), 10 => Get<Float16>("float16"),
            11 => Get<double>("float64"), 12 => Get<uint>("uint32"), 13 => Get<ulong>("uint64"),
            16 => Get<BFloat16>("bfloat16"), _ => throw Invalid()
        };

        object Get<T>(string elementType) where T : unmanaged
        {
            // Read directly into the final managed array. The sender cannot control
            // this allocation until rank, element count, byte length and quota agree.
            var values = GC.AllocateUninitializedArray<T>(count);
            var bytes = MemoryMarshal.AsBytes(values.AsSpan());
            reader.BaseStream.ReadExactly(bytes);
            if (type == 9 && bytes.ContainsAnyExcept((byte)0, (byte)1)) throw Invalid();
            if (input) return NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(values, dimensions));
            return new OnnxInferenceOutput(name, elementType, dimensions, values);
        }
    }
}
