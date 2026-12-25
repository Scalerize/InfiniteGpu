using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Compute.Models;

internal static partial class TransferAudit
{
    private sealed partial class SpatialAudit
    {
        private void CheckPly(string path, int outputMiB, CancellationToken ct) =>
            ValidatePly(path, _network.Spatial!.Decoder, outputMiB, ct);
    }

    internal static void ValidatePly(string path, LiToConfiguration decoder, int outputMiB, CancellationToken ct)
    {
        using var stream = File.OpenRead(path);
        ReadOnlySpan<byte> prefix = "ply\nformat binary_little_endian 1.0\nelement vertex "u8;
        var bytes = new byte[decoder.VertexHeader(int.MaxValue).Length];
        int length = (int)Math.Min(stream.Length, bytes.Length);
        stream.ReadExactly(bytes.AsSpan(0, length));
        if (!bytes.AsSpan().StartsWith(prefix) ||
            !Utf8Parser.TryParse(bytes.AsSpan(prefix.Length, length - prefix.Length), out int vertices, out _) ||
            vertices < 0 || vertices % decoder.Expansion != 0 || vertices / decoder.Expansion > decoder.CellLimit(outputMiB))
            throw new InvalidDataException("Invalid Gaussian vertex count.");
        var header = Encoding.ASCII.GetBytes(decoder.VertexHeader(vertices));
        if (!bytes.AsSpan().StartsWith(header) || stream.Length != header.Length + (long)vertices * decoder.VertexBytes)
            throw new InvalidDataException("Mismatched Gaussian PLY layout.");
        stream.Position = header.Length;
        int width = decoder.VertexBytes / sizeof(float);
        int rows = Math.Max(1, (128 * 1024) / decoder.VertexBytes);
        var buffer = new float[checked(rows * width)];
        for (int first = 0; first < vertices;)
        {
            ct.ThrowIfCancellationRequested();
            int count = Math.Min(rows, vertices - first);
            var tile = buffer.AsSpan(0, count * width);
            stream.ReadExactly(MemoryMarshal.AsBytes(tile));
            foreach (float value in tile)
                if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite Gaussian geometry.");
            for (int row = 0; row < count; ++row)
            {
                var item = tile.Slice(row * width, width);
                float norm = 0;
                foreach (float q in item[^4..]) norm += q * q;
                if (Math.Abs(norm - 1) > 1e-4 || item[3] != 0 || item[4] != 0 || item[5] != 0)
                    throw new InvalidDataException("Invalid Gaussian orientation or normal.");
            }
            first += count;
        }
        Console.WriteLine($"Verified PLY {vertices} Gaussian vertices from {vertices / decoder.Expansion} occupied cells, " +
            $"{stream.Length} B, finite coefficients and unit rotations.");
    }
}
