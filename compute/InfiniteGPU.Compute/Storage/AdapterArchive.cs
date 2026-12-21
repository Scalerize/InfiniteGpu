using System.Buffers.Binary;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

/// <summary>Repack exactly the requested q,v LoRA tensors when worker boundaries change on resume.</summary>
public static class AdapterArchive
{
    private sealed record Entry(long[] Shape, ReadOnlyMemory<byte> Data);

    public static byte[] Select(StageDefinition stage, IEnumerable<byte[]> checkpoints)
    {
        var shape = stage.Config.Shape;
        int rank = stage.Workload.AdapterRank;
        if (rank == 0) throw new InvalidOperationException("No adapters in this job.");
        var required = new SortedDictionary<string, long[]>(StringComparer.Ordinal);
        for (int layer = stage.Layers.Start; layer < stage.Layers.End; layer++)
        {
            foreach (var projection in new[] { "q", "v" })
            {
                string key = $"base_model.model.model.layers.{layer}.self_attn.{projection}_proj.";
                required.Add(key + "lora_A.weight", [rank, shape.Width]);
                required.Add(key + "lora_B.weight", [projection == "q" ? shape.QueryWidth : shape.KeyValueWidth, rank]);
            }
        }

        var selected = new Dictionary<string, Entry>(StringComparer.Ordinal);
        int size = 0;
        foreach (var bytes in checkpoints)
        {
            if (bytes.Length < 10) throw new InvalidDataException("Missing checkpoint.");
            var length = BinaryPrimitives.ReadInt64LittleEndian(bytes);
            if (length is < 2 or > 16777216 || length > bytes.Length - 8)
                throw new InvalidDataException("Invalid checkpoint metadata.");
            var contents = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
            SafeTensorArchive.ParseHeader(contents, string.Empty, bytes.AsSpan(8, (int)length).ToArray(), bytes.Length);
            foreach (var (name, tensor) in contents)
            {
                if (!required.TryGetValue(name, out var dimensions)) continue;
                tensor.Validate(new TensorShape(name, dimensions));
                if (tensor.DType != "F32" || !selected.TryAdd(name, new(dimensions,
                    bytes.AsMemory(checked((int)tensor.Offset), checked((int)tensor.Length)))))
                    throw new InvalidDataException("Duplicate or incompatible adapter.");
                size = checked(size + (int)tensor.Length);
            }
        }

        if (selected.Count != required.Count) throw new InvalidDataException("Missing adapter layer.");
        int position = 0;
        var header = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (string name in required.Keys)
        {
            var entry = selected[name];
            var end = checked(position + entry.Data.Length);
            header.Add(name, new { dtype = "F32", shape = entry.Shape, data_offsets = new[] { position, end } });
            position = end;
        }
        var encoded = JsonSerializer.SerializeToUtf8Bytes(header);
        var aligned = (encoded.Length + 7) & ~7;
        var output = GC.AllocateUninitializedArray<byte>(checked(8 + aligned + size));
        BinaryPrimitives.WriteInt64LittleEndian(output, aligned);
        output.AsSpan(8, aligned).Fill(0x20);
        encoded.CopyTo(output, 8);
        position = 8 + aligned;
        foreach (string name in required.Keys)
        {
            selected[name].Data.Span.CopyTo(output.AsSpan(position));
            position += selected[name].Data.Length;
        }
        return output;
    }
}
