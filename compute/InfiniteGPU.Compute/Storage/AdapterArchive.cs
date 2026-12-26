using System.Buffers.Binary;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

public static partial class AdapterArchive
{
    /// <summary>Repack only the logical targets assigned to this worker after a repartition.</summary>
    public static byte[] Select(StageDefinition stage, IEnumerable<byte[]> checkpoints)
    {
        var layout = new AdapterCheckpoint(stage);
        var output = layout.Allocate(out int offset);
        if (layout.Matrices.IsEmpty) return output;
        var selection = AdapterSelection.For(stage, layout);
        var required = new Dictionary<string, (AdapterCheckpoint.Matrix Matrix, int Offset)>(StringComparer.Ordinal);
        foreach (var item in layout.Matrices)
        {
            required.Add(item.Name, (item, offset));
            offset = checked(offset + (int)item.Length);
        }
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in checkpoints)
        {
            if (file.Length < 10) throw new InvalidDataException("Missing checkpoint.");
            var length = BinaryPrimitives.ReadInt64LittleEndian(file);
            if (length < 2 || length > file.Length - 8)
                throw new InvalidDataException("Invalid checkpoint metadata.");
            var contents = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
            SafeTensorArchive.ParseHeader(contents, string.Empty, file.AsSpan(8, (int)length).ToArray(), file.Length);
            foreach (var (name, tensor) in contents)
            {
                if (!required.TryGetValue(name, out var item)) continue;
                var source = selection?.Source(item.Matrix) ?? new AdapterSelection.Factor(item.Matrix.Rows, item.Matrix.Columns, default);
                tensor.Validate(new TensorShape(name, [source.Rows, source.Columns]));
                if (tensor.DType != "F32" || !written.Add(name))
                    throw new InvalidDataException("Duplicate or incompatible adapter.");
                if (selection == null)
                {
                    file.AsSpan(checked((int)tensor.Offset), checked((int)tensor.Length)).CopyTo(output.AsSpan(item.Offset));
                    continue;
                }
                var remaining = output.AsSpan(item.Offset, checked((int)item.Matrix.Length));
                foreach (var part in source.Parts(item.Matrix, tensor.Offset))
                {
                    file.AsSpan(checked((int)part.Start), checked((int)part.Length)).CopyTo(remaining);
                    remaining = remaining[(int)part.Length..];
                }
                if (!remaining.IsEmpty) throw new InvalidDataException("Incomplete adapter matrix.");
            }
        }
        if (written.Count != required.Count) throw new InvalidDataException("Missing adapter layer.");
        return output;
    }
}
