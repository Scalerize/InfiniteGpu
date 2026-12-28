using System.IO;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop.Services.Isolation;

/// <summary>Fixed-width local capability data. The graph and task cannot supply a device or a rate.</summary>
internal static class InferenceTimings
{
    internal static void Write(BinaryWriter writer, OnnxTimingsDto? timings)
    {
        if (timings == null)
        {
            writer.Write((byte)0);
            return;
        }
        if (!timings.Valid) throw InferenceProtocol.Invalid();
        Write(timings.Cpu);
        Write(timings.Gpu);
        Write(timings.Npu);

        void Write(KernelTiming[] values)
        {
            writer.Write((byte)values.Length);
            foreach (var sample in values)
            {
                writer.Write((byte)(sample.Operation switch
                {
                    "MatMul" => 1, "Gemm" => 2, "Conv" => 3, "ConvTranspose" => 4, "Attention" => 5,
                    _ => throw InferenceProtocol.Invalid()
                }));
                writer.Write(sample.SmallWork);
                writer.Write(sample.LargeWork);
                writer.Write(sample.SmallRun);
                writer.Write(sample.LargeRun);
                writer.Write(sample.Setup);
                writer.Write(sample.Dispatch);
                writer.Write(sample.CopyPerByte);
            }
        }
    }

    internal static OnnxTimingsDto? Read(BinaryReader reader)
    {
        int count = reader.ReadByte();
        if (count == 0) return null;
        var timings = new OnnxTimingsDto(Read(count), Read(reader.ReadByte()), Read(reader.ReadByte()));
        return timings.Valid ? timings : throw InferenceProtocol.Invalid();

        KernelTiming[] Read(int length)
        {
            if (length > OnnxTimingsDto.MaximumFamilies) throw InferenceProtocol.Invalid();
            var result = new KernelTiming[length];
            for (var i = 0; i < length; ++i)
            {
                string op = reader.ReadByte() switch
                {
                    1 => "MatMul", 2 => "Gemm", 3 => "Conv", 4 => "ConvTranspose", 5 => "Attention",
                    _ => throw InferenceProtocol.Invalid()
                };
                result[i] = new(op, reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(), reader.ReadInt64(),
                    reader.ReadInt64(), reader.ReadInt64(), reader.ReadDouble());
            }
            return result;
        }
    }
}
