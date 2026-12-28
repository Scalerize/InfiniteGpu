using System.Security.Cryptography;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Storage;

public sealed partial class TensorCache
{
    private static async Task<bool> WriteConvertedAsync(HubClient.RangeReader source, WeightSlice tensor, FileStream? output,
        StageArchive? archive, HubProgress acquired, IncrementalHash? sha, CancellationToken ct)
    {
        long written = 0;
        bool sequential = true;
        var target = output ?? archive?.Stream ?? throw TensorSource.Invalid();
        long start = output == null ? archive!.Offset(tensor.Name) : 0;
        await new TensorTransfer(source, tensor).CopyAsync(Write, target, start, ct);
        if (written != tensor.Length || source.Position != TensorSource.End(tensor))
            throw TensorSource.Invalid();
        return sequential;

        async ValueTask Write(long offset, ReadOnlyMemory<byte> data, CancellationToken token)
        {
            if (offset < 0 || offset > tensor.Length - data.Length) throw TensorSource.Invalid();
            if (archive != null) await archive.WriteAsync(tensor.Name, offset, data, token);
            if (output != null)
            {
                sequential &= written == offset;
                if (sequential) sha!.AppendData(data.Span);
                await RandomAccess.WriteAsync(output.SafeFileHandle, data, offset, token);
            }
            written += data.Length;
            acquired.Report(data.Length);
        }
    }

    // Large transposes are written by stripe. Always key the cache by the final native byte sequence.
    private static async Task<string> ConvertedHashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
    }
}
