using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Google.Protobuf;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed partial class CaptureTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PackedGgufCanRunAsAnUnrelatedGraphWithExactBlockReads(bool volumes, bool tensor)
    {
        const int limit = 1 << 20;
        var root = Directory.CreateTempSubdirectory("InfiniteGPU-Gguf-");
        try
        {
            var model = AdmissionTests.Weighted();
            var expected = model.Clone();
            var names = volumes
                ? new[] { "module-00001-of-00002.gguf", "module-00002-of-00002.gguf" }
                : ["other.GGUF"];
            await File.WriteAllTextAsync(Path.Combine(root.FullName, "config.json"), """{"model_type":"unknown"}""");
            for (int i = 0; i < names.Length; ++i)
                File.WriteAllBytes(Path.Combine(root.FullName, names[i]), PackedMatrices(i, volumes));
            using var hub = new HubClient(new RepositoryFixture(root.FullName));
            const string id = RepositoryFixture.Repository;
            const string revision = RepositoryFixture.Revision;
            var snapshot = await hub.SnapshotAsync(id + "/" + names[0], revision, limit, default);
            Assert.Equal(names, snapshot.Shards.Select(s => s.Remote));
            long stored = snapshot.Shards.Sum(s => s.SourceBytes);
            Assert.True(stored < 8192);
            foreach (var initializer in model.Graph.Initializer)
            {
                var file = snapshot.Shards.Single(s => s.Storage!.Logical.ContainsKey(initializer.Name));
                var logical = file.Storage!.Logical[initializer.Name];
                initializer.DataLocation = TensorProto.Types.DataLocation.External;
                initializer.RawData = ByteString.Empty;
                initializer.ExternalData.Add(new StringStringEntryProto { Key = "location", Value = file.Alias });
                initializer.ExternalData.Add(new StringStringEntryProto { Key = "offset", Value = logical.Offset.ToString(CultureInfo.InvariantCulture) });
                initializer.ExternalData.Add(new StringStringEntryProto { Key = "length", Value = logical.Length.ToString(CultureInfo.InvariantCulture) });
            }
            var original = model.ToByteArray();
            var bound = OnnxCapture.Bind(snapshot, original, Proof(model, original, snapshot), limit, default);
            var source = snapshot.BindGraph(bound);
            using var stream = new MemoryStream(bound);
            var package = await PinnedOnnxPackage.InspectAsync(hub, source, stream, limit, limit, default);
            Assert.NotNull(package);
            Assert.Equal(8192L, package.WeightBytes);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                hub.OpenGraphRangesAsync(source, names, 8191, true, default));
            await VerifyBandsAsync(hub, source, names[0], limit);
            var index = await PinnedOnnxPackage.PrepareAsync(hub, package, bound, default);
            var spec = new OnnxCompilationDto(limit, 16, package, limit);
            var feeds = new[] { Input("input", Enumerable.Range(1, 32).Select(n => (float)n).ToArray(), 1, 32) };
            var stages = Compiler.CompileSource(index.Graph, feeds, 0, null, 2, default, 1,
                [new(1 << 20, 1L << 30)], spec, index.Files, tensorParallel: tensor).ToArray();
            var expanded = new List<CompiledOnnxStage>();
            long bytes = 0;
            foreach (var stage in stages)
                expanded.Add(stage with { ModelBytes = await PinnedOnnxPackage.ExpandAsync(hub,
                    spec with { MaxStageModelBytes = stage.MaterializedBytes }, stage.ModelBytes, default, n => bytes += n) });
            // A column split through a boundary block can transfer the same packed block to both PCs.
            Assert.InRange(bytes, 32 * (18 + 34), (tensor ? 2 : 1) * 32 * (18 + 34));
            Inference.Compare(expected.ToByteArray(), expanded, feeds);
            var training = await hub.ReadTrainingWeightsAsync(snapshot, limit, default);
            var packedData = training.Where(t => t.Key.EndsWith(".safetensors", StringComparison.Ordinal))
                .OrderBy(t => t.Key, StringComparer.Ordinal).SelectMany(t =>
                    t.Value.Skip(8 + (int)BinaryPrimitives.ReadInt64LittleEndian(t.Value))).ToArray();
            Assert.Equal(expected.Graph.Initializer.SelectMany(t => t.RawData), packedData);
            string input = Path.Combine(root.FullName, "graph.onnx");
            await File.WriteAllBytesAsync(input, bound);
            var merged = await OnnxPackage.PrepareAsync(hub, source, input, root.FullName, limit, default);
            Inference.Compare(await File.ReadAllBytesAsync(merged.Path), expanded, feeds);
        }
        finally { root.Delete(true); }
    }

    private static async Task VerifyBandsAsync(HubClient hub, HubGraph graph, string name, int limit)
    {
        var reader = await hub.OpenGraphRangesAsync(graph, [name], limit, false, default);
        byte[] columns = new byte[32 * 7 * 4];
        GraphRange stripe = new(name, 4L * 12, 4L * 32, 4 * 7, columns);
        Assert.Equal(32 * 18, await reader.ReadAsync([stripe], limit, default));
        Assert.Equal(Enumerable.Range(0, 32 * 7).Select(i => i / 7 == i % 7 + 12 ? 2f : 0f),
            MemoryMarshal.Cast<byte, float>(columns).ToArray());
        byte[] cross = new byte[4 * 37];
        Assert.Equal(3 * 18, await reader.ReadAsync([new(name, 31 * 4, cross.Length, cross.Length, cross)], limit, default));
        Assert.Equal(2f, BitConverter.ToSingle(cross.AsSpan(8)));
        Assert.Equal(2f, BitConverter.ToSingle(cross.AsSpan(35 * 4)));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAsync([stripe with { Start = 3 }], limit, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAsync([stripe with { Start = 4092 }], limit, default));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            reader.ReadAsync([new(name, 0, 4, 4, new byte[4])], 17, default));
    }

    // w0 and w1 are the same diagonal matrices as AdmissionTests.Weighted. This writer
    // produces only the test vectors, independently of any InfiniteGPU packer.
    private static byte[] PackedMatrices(int part, bool split)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        int[] matrices = split ? [part] : [0, 1];
        writer.Write(0x46554747);
        writer.Write(3);
        writer.Write(matrices.LongLength);
        writer.Write(split ? 4L : 1L);
        Write("general.architecture");
        writer.Write(8);
        Write("unrelated");
        if (split)
        {
            Number("split.no", part);
            Number("split.count", 2);
            Number("split.tensors.count", 2);
        }
        foreach (int matrix in matrices)
        {
            Write("w" + matrix);
            writer.Write(2);
            writer.Write(32L);
            writer.Write(32L);
            writer.Write((int)(matrix == 0 ? GgmlType.Q4_0 : GgmlType.Q8_0));
            writer.Write(!split && matrix == 1 ? 32 * 18L : 0L);
        }
        while (buffer.Length % 32 != 0) writer.Write((byte)0);
        foreach (int matrix in matrices)
            for (int i = 0; i < 32; ++i)
            {
                writer.Write(BitConverter.HalfToUInt16Bits((Half)1));
                if (matrix == 0)
                    for (int n = 0; n < 16; ++n)
                        writer.Write((byte)(0x88 + (i == n ? 2 : i == n + 16 ? 0x20 : 0)));
                else
                    for (int n = 0; n < 32; ++n) writer.Write((byte)(i == n ? 3 : 0));
            }
        return buffer.ToArray();
        void Write(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            writer.Write(bytes.LongLength);
            writer.Write(bytes);
        }
        void Number(string name, int value) { Write(name); writer.Write(4); writer.Write(value); }
    }
}
