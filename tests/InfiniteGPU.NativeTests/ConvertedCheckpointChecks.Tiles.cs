using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;

internal static partial class ConvertedCheckpointChecks
{
    // Neither axis is a convenient power of two. The second convolution also spans multiple stripes per plane.
    private static async Task TestTilesAsync(DirectoryInfo temp)
    {
        foreach (var (channels, inputs, area) in new[] { (257, 259, 9), (769, 769, 3), (853, 1531, 1) })
        {
            string dir = temp.CreateSubdirectory($"conv-{channels}").FullName;
            const string file = "flax_model.msgpack";
            var data = new byte[channels * inputs * area * sizeof(float)];
            new Random(23).NextBytes(data);
            string path = Path.Combine(dir, file);
            using (var stream = File.Create(path))
            {
                stream.WriteByte(0x81);
                Key(stream, "projection.kernel");
                ArrayValue(stream, [area, inputs, channels], "float32", data);
            }

            long bytes = new FileInfo(path).Length;
            using var hub = new HubClient(new RepositoryFixture(dir));
            var tensor = new WeightSlice("projection.weight", file, bytes - data.Length, data.Length, "F32",
                [channels, inputs, area]) { SourceLayout = new(true, null, -1) };
            Uri address = HubLocation.Parse(RepositoryFixture.Repository).Resolve(RepositoryFixture.Revision, file);
            var target = temp.CreateSubdirectory($"converted-{channels}");
            int writes = 0;
            using var reader = new HubClient.RangeReader(hub, address, tensor.Offset, bytes - 1, bytes, default);
            await using (var stage = await StageArchive.CreateAsync(target.FullName, [tensor], 8L << 20, default))
            {
                await new TensorTransfer(reader, tensor).CopyAsync((offset, slice, ct) =>
                {
                    writes++;
                    return stage.WriteAsync(tensor.Name, offset, slice, ct);
                }, stage.Stream, stage.Offset(tensor.Name), default);
                stage.Complete();
            }
            var result = new SafeTensorArchive(target.FullName).Tensors.Single();
            using var input = File.OpenRead(result.File);
            input.Position = result.Offset;
            var converted = new byte[data.Length];
            input.ReadExactly(converted);
            var source = MemoryMarshal.Cast<byte, int>(data);
            var output = MemoryMarshal.Cast<byte, int>(converted);
            for (int c = 0; c < channels; c++)
            for (int i = 0; i < inputs; i++)
            for (int s = 0; s < area; s++)
                Require(source[(s * inputs + i) * channels + c] == output[(c * inputs + i) * area + s],
                    "Incorrect tiled Flax kernel permutation.");
            Require(reader.Requests == 1 && writes < source.Length, "Excessive kernel transfers.");
            Console.WriteLine($"PASS Flax [{area},{inputs},{channels}] {data.Length} B, 1 range, {writes} final writes");
        }
    }
}
