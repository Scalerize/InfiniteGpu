using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

internal static class CtcProjectionChecks
{
    internal static void Verify()
    {
        set_num_threads(1);
        long tensors = Tensor.TotalCount;
        var temp = Directory.CreateTempSubdirectory("InfiniteGPU-CtcScores-");
        try
        {
            using var scope = NewDisposeScope();
            using var frozen = no_grad();
            const int symbols = 4099, width = 4, frames = 769;
            int tile = CtcScores.Columns(symbols, width, frames);
            if (tile >= symbols || CtcScores.Columns(32, 768, frames) != 32 ||
                CtcScores.Workspace(symbols, frames) >= (long)frames * symbols)
                throw new InvalidDataException("Tile selection ignored vocabulary size.");
            var weight = new float[symbols * width];
            var bias = new float[symbols];
            weight[0] = 4;
            weight[width + 1] = 4;
            weight[(symbols - 2) * width + 1] = 4; // Tie across tiles, lowest ID wins.
            weight[(symbols - 1) * width + 2] = 4;
            weight[2 * width + 3] = 4;
            weight[(tile + 1) * width + 3] = 4;
            bias[tile + 1] = 0.125f;

            string directory = temp.FullName;
            string source = Path.Combine(directory, "raw.bin");
            using (var file = File.Create(source))
            {
                file.Write(MemoryMarshal.AsBytes(weight.AsSpan()));
                file.Write(MemoryMarshal.AsBytes(bias.AsSpan()));
            }
            int bytes = weight.Length * sizeof(float);
            LocalCheckpoint.Write(directory, [
                new("plain.weight", source, 0, bytes, "F32", [symbols, width]),
                new("plain.bias", source, bytes, symbols * 4, "F32", [symbols]),
                new("point.weight", source, 0, bytes, "F32", [symbols, width, 1]),
                new("point.bias", source, bytes, symbols * 4, "F32", [symbols])
            ]);
            var archive = new SafeTensorArchive(directory);
            // The final token of the first window repeats at the next window's first frame.
            int[] pattern = [1, 1, 0, 1, 2, 1, 3, 0];
            float[] data = new float[frames * width];
            for (int i = 0; i < frames; i++) data[i * width + pattern[i % pattern.Length]] = 1;
            var input = tensor(data).view(1, frames, width);
            var expected = new List<long>();
            var scores = nn.functional.linear(input, tensor(weight).view(symbols, width), tensor(bias));
            var top = scores.argmax(-1).contiguous();
            foreach (long symbol in MemoryMarshal.Cast<byte, long>(top.bytes))
            {
                // Capture uncollapsed IDs first for an independent two-window reference.
                expected.Add(symbol);
            }
            long[] sequence = [.. expected, .. expected];
            var reference = sequence.Where((s, i) => s != 0 && (i == 0 || s != sequence[i - 1])).ToArray();
            foreach (var (name, threshold) in new[] { ("plain", 0), ("plain", 1), ("point", 0) })
            {
                using var weights = new ModelWeights(archive, default, streamFromBytes: threshold);
                var actual = new List<long>();
                var ctc = new CtcProjection(weights, name, 0, actual, default);
                ctc.Consume(input);
                ctc.Consume(input);
                if (!actual.SequenceEqual(reference)) throw new InvalidDataException("Tiled CTC changed the selected symbols.");
            }
            Console.WriteLine($"PASS CTC {frames} x {symbols}, {tile} columns per tile, dense and streamed linear " +
                $"and pointwise projections, {reference.Length} identical collapsed IDs across two windows.");
        }
        finally { temp.Delete(true); }
        if (Tensor.TotalCount != tensors) throw new InvalidDataException("Retained CTC projection tensors.");
    }
}
