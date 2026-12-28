using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public sealed record GraphWeightFile(string Location, string LocalFile, long Bytes,
    IReadOnlyDictionary<string, WeightSlice>? Tensors)
{
    internal GraphStorage? Storage { get; init; }

    /// <summary>Inline package imports use exactly the same physical mapping as staged transfers.</summary>
    public async ValueTask CopyRangeAsync(FileStream source, Stream output, long start, long length,
        Memory<byte> buffer, CancellationToken ct)
    {
        if (source.Length != Bytes || start < 0 || length < 0 ||
            start > (Storage?.AddressBytes ?? Bytes) - length || buffer.Length < 4)
            throw TensorSource.Invalid();
        while (length > 0)
        {
            ct.ThrowIfCancellationRequested();
            int take = (int)Math.Min(buffer.Length & ~3, length);
            var target = buffer[..take];
            if (Storage == null)
            {
                source.Position = start;
                await source.ReadExactlyAsync(target, ct).ConfigureAwait(false);
            }
            else
            {
                foreach (var piece in Storage.Split(new(Location, start, take, take, target)))
                {
                    source.Position = piece.Start;
                    await piece.FillAsync(read => source.ReadExactlyAsync(read, ct), ct).ConfigureAwait(false);
                }
            }
            await output.WriteAsync(target, ct).ConfigureAwait(false);
            start += take;
            length -= take;
        }
    }
}
