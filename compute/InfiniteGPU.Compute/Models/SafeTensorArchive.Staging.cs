using System.Buffers;
using InfiniteGPU.Compute.Execution;

namespace InfiniteGPU.Compute.Models;

public sealed partial class SafeTensorArchive
{
    /// <summary>Copy only this stage into a fresh private workspace. The child never needs access to the provider cache.</summary>
    public static async Task<long> StageAsync(IWeights source, StageDefinition definition, string directory, CancellationToken ct)
    {
        var assigned = WeightLayout.ForStage(definition.Config.Shape, definition.Layers, definition.Workload.ReturnToEmbedding);
        var weights = new List<WeightSlice>();
        foreach (var shape in assigned)
        {
            var slice = source.Resolve(shape.Name);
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
                input.Position = slice.Offset;
                long left = slice.Length;
                while (left > 0)
                {
                    var bytes = buffer.AsMemory(0, (int)Math.Min(left, buffer.Length));
                    await input.ReadExactlyAsync(bytes, ct);
                    await archive.Stream.WriteAsync(bytes, ct);
                    left -= bytes.Length;
                }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        archive.Complete();
        return archive.Bytes;
    }
}
