using System.Buffers;
using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Compute.Models;

public sealed partial class SafeTensorArchive
{
    /// <summary>Copy only this stage into a fresh private workspace. The child never needs access to the provider cache.</summary>
    public static async Task<long> StageAsync(IWeights source, StageDefinition definition, string directory, CancellationToken ct)
    {
        var model = definition.Config.Shape;
        var assigned = WeightLayout.ForStage(model, definition.Layers, definition.Workload.ReturnToEmbedding);
        Dictionary<string, TensorShape>? originals = null;
        var weights = new List<WeightSlice>();
        foreach (var shape in assigned)
        {
            ct.ThrowIfCancellationRequested();
            var slice = source.Resolve(shape.Name);
            if (definition.Layers.Slice is { } rank && !slice.Dimensions.AsSpan().SequenceEqual(shape.Dimensions))
            {
                // A local checkpoint is full-sized. A verified provider cache may
                // already contain the compact shape, in which case copy it directly.
                originals ??= WeightLayout.RemoteStage(model, definition.Layers, definition.Workload.ReturnToEmbedding)
                    .ToDictionary(t => t.Name, StringComparer.Ordinal);
                slice.Validate(originals[shape.Name]);
                slice = WeightLayout.Assigned(model, rank, slice);
            }
            slice.Validate(shape);
            weights.Add(slice);
        }

        await using var archive = await StageArchive.CreateAsync(directory, weights, definition.PeakBytes, ct);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(1 << 20);
        try
        {
            foreach (var slice in weights)
            {
                ct.ThrowIfCancellationRequested();
                await using var input = new FileStream(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read, 1,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
                bool strided = slice.SourceLayout is { Stride: > 0 };
                var bands = slice.SourceLayout is { Split: true } sourceLayout ? sourceLayout.Parts : null;
                for (int i = 0; i < (bands?.Length ?? 1); ++i)
                {
                    input.Position = bands?[i].Start ?? slice.Offset;
                    long left = bands?[i].Length ?? slice.Length;
                    while (left > 0)
                    {
                        var bytes = buffer.AsMemory(0, (int)Math.Min(left, buffer.Length));
                        if (strided) await ReadColumnsAsync(input, slice, slice.Length - left, bytes, ct);
                        else await input.ReadExactlyAsync(bytes, ct);
                        await archive.Stream.WriteAsync(bytes, ct);
                        left -= bytes.Length;
                    }
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        archive.Complete();
        return archive.Bytes;
    }

    private static async ValueTask ReadColumnsAsync(FileStream input, WeightSlice tensor, long position,
        Memory<byte> data, CancellationToken ct)
    {
        long stride = tensor.SourceLayout!.Stride;
        long width = tensor.Length / tensor.SourceLayout.StrideRows;
        while (!data.IsEmpty)
        {
            long column = position % width;
            input.Position = checked(tensor.Offset + position / width * stride + column);
            int count = (int)Math.Min(data.Length, width - column);
            await input.ReadExactlyAsync(data[..count], ct);
            position += count;
            data = data[count..];
        }
    }
}
