using System.Buffers.Binary;
using System.Security.Cryptography;
using InfiniteGPU.Compute.Models;

internal static partial class DenoisingChecks
{
    // Digests from independent decode_tile and decode_tiles implementations,
    // ComfyUI-FITQ a2bcf58d026b52ce99f8e5274bb274e9ca26464b fitq_comfy/spec.py.
    // The test word streams are synthetic, with no dependency on a trained model.
    private static void FitqTiles()
    {
        foreach (var (size, digest) in new[]
        {
            (16, "b8a702a5d995f8c266c745afa58cc65eedb15dec98801183773d0dd498ae890f"),
            (20, "6ec44054e08df67dd02a3a106e26780954758de434a05542b2b8a41401bbdf5f"),
            (24, "ffbd45021c164998c6b226b609657059d68f6b48b02d5e2d693cf410dd52306d"),
            (28, "42a86c59d91ea648a930ff3c22218e8e6872db2eb5f11b170c77ef22a03b5790"),
            (32, "fa76618fe39bf6512160a0a0c0ed99a2baee1549b4e3f671e36cc5d0064c5b0d"),
            (40, "49ecafbf2b99ad7709cf8790072f4322a5618dfd59856b6d2f3e534113b72e99"),
            (48, "b7feee414d52645322036345dea60aea1037c5363cd869cb4114ebee9f6f48dc"),
        })
        {
            var code = FitqCode.FromWords(size);
            uint[] words = Enumerable.Range(1, size).Select(i => unchecked((uint)i * 0x9E3779B9u) ^ 0x04030201u).ToArray();
            var tile = new float[256];
            for (int row = 0; row < 16; ++row)
                code.Row(words, row, 1, 1, tile.AsSpan(row * 16, 16));
            byte[] values = tile.Select(v => checked((byte)(v + code.Centre256 / 256f))).ToArray();
            if (Convert.ToHexStringLower(SHA256.HashData(values)) != digest)
                throw new InvalidDataException($"The {code.Name} ring differs from its reference.");
        }
    }

    private static async Task LosslessTilesAsync(string file, CancellationToken ct)
    {
        // Prefix codes 0, 10 and 11. Two slices, each containing six groups
        // of 128 lanes. The last logical row ends before the padding bytes.
        const string stem = "projection.";
        const int rows = 95, columns = 129, lanes = 128, groups = 6;
        const int words = lanes * 3;
        var layout = new AmaLayout(rows, columns, 2, false);
        var blob = new byte[layout.StreamOffset + (words * 2 + 512) * 4 + layout.Padded];
        var segments = layout.Split(stem + "weight", blob.Length);
        var tensors = new Dictionary<string, WeightSlice>();
        foreach (var part in segments)
        {
            var (offset, length, dimensions) = part.Slice(0, blob.Length, [blob.Length]);
            tensors.Add(part.Name, new(part.Name, file, offset, length, "U8", dimensions));
        }
        var projection = AmaProjection.Bind(tensors[stem + "weight"], key => tensors.GetValueOrDefault(key));
        for (int i = 0; i < 256; ++i)
        {
            blob[2 * i] = (byte)(i < 128 ? 1 : 2);
            blob[2 * i + 1] = (byte)(i < 128 ? 62 : i < 192 ? 63 : 64);
        }
        var expected = new float[rows * columns];
        for (int slice = 0; slice < 2; ++slice)
        {
            BinaryPrimitives.WriteInt32LittleEndian(blob.AsSpan(512 + 4 * (slice + 1)), words * (slice + 1));
            for (int lane = 0; lane < lanes; ++lane)
            {
                int bits = 0;
                for (int step = 0; step < groups * 8; ++step)
                {
                    int i = ((slice * groups + step / 8) * lanes + lane) * 8 + step % 8;
                    int symbol = i % 3;
                    foreach (char bit in symbol switch { 0 => "0", 1 => "10", _ => "11" })
                    {
                        int word = slice * words + (bits / 32) * lanes + lane;
                        int index = (int)layout.StreamOffset + word * 4 + 3 - bits % 32 / 8;
                        if (bit == '1') blob[index] |= (byte)(128 >> (bits % 8));
                        bits++;
                    }
                    if (i >= expected.Length) continue;
                    byte low = (byte)(i & 255);
                    blob[projection.Values.Offset + i] = low;
                    expected[i] = BitConverter.Int32BitsToSingle(((62 + symbol) * 256 + low) << 16);
                }
            }
        }
        await File.WriteAllBytesAsync(file, blob, ct);
        using (var source = new AmaRows(projection))
        {
            foreach (var (start, count) in new[] { (0, rows), (42, 18), (rows - 1, 1) })
            {
                var values = new float[columns * count];
                source.ReadRows(start, count, values, ct);
                if (!values.AsSpan().SequenceEqual(expected.AsSpan(start * columns, values.Length)))
                    throw new InvalidDataException("A partial read changed a lossless matrix.");
            }
        }
        foreach (int index in new[] { 0, 512, 520, 516 })
        {
            blob[index] ^= 128;
            await File.WriteAllBytesAsync(file, blob, ct);
            await ExpectFailureAsync(() =>
            {
                using var invalid = new AmaRows(projection);
                invalid.ReadRows(0, rows, new float[rows * columns], ct);
                return Task.CompletedTask;
            });
            blob[index] ^= 128;
        }
    }
}
