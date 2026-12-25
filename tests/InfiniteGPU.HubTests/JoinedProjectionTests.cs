using System.Text.Json;
using InfiniteGPU.Compute.Models;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed class JoinedProjectionTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("igpu-joined-");
    public void Dispose() => _root.Delete(true);

    private const string Attention = "model.layers.13.self_attn.";
    private const string Feed = "model.layers.13.mlp.";

    [Theory]
    [InlineData(32, 32, 32)]
    [InlineData(64, 16, 48)]
    [InlineData(8, 1, 16)]
    public void QueryWidthComesFromTheOutputProjectionEvenAcrossShards(int query, int kv, int input)
    {
        int rows = query + 2 * kv;
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        Store("a.safetensors", Attention + "qkv_proj.weight", rows, input);
        Store("b.safetensors", Attention + "o_proj.weight", input, query);
        File.WriteAllBytes(Path.Combine(_root.FullName, "model.safetensors.index.json"),
            JsonSerializer.SerializeToUtf8Bytes(new { weight_map = index }));
        var archive = new SafeTensorArchive(_root.FullName);
        JoinedProjections.ExpandIndex(index);
        Assert.Equal(4, archive.Tensors.Count);
        Assert.All(archive.Tensors, t => Assert.Equal(index[t.Name], Path.GetFileName(t.File)));
        var q = archive.Resolve(Attention + "q_proj.weight");
        var k = archive.Resolve(Attention + "k_proj.weight");
        var v = archive.Resolve(Attention + "v_proj.weight");
        Assert.Equal(new long[] { query, input }, q.Dimensions);
        Assert.Equal(new long[] { kv, input }, k.Dimensions);
        Assert.Equal(k.Dimensions, v.Dimensions);
        Assert.Equal(q.Offset + q.Length, k.Offset);
        Assert.Equal(k.Offset + k.Length, v.Offset);
        Assert.Equal(new FileInfo(v.File).Length, v.Offset + v.Length);
        Assert.Equal(2L * rows * input, q.Length + k.Length + v.Length);

        void Store(string file, string name, int n, int d)
        {
            index.Add(name, file);
            var header = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
            {
                [name] = new { dtype = "BF16", shape = new[] { n, d }, data_offsets = new[] { 0, n * d * 2 } }
            });
            using var stream = File.Create(Path.Combine(_root.FullName, file));
            using var writer = new BinaryWriter(stream);
            writer.Write(header.LongLength);
            writer.Write(header);
            writer.Write(new byte[n * d * 2]);
        }
    }

    [Fact]
    public void PackedRowsKeepTheirModulesQuantizationSettingsAndAlignedCoefficients()
    {
        var entries = new Dictionary<string, WeightSlice>(StringComparer.Ordinal);
        var config = JsonSerializer.SerializeToElement(new
        {
            quantization = new Dictionary<string, object>
            {
                ["bits"] = 8, ["group_size"] = 32,
                [Attention + "qkv_proj"] = new { bits = 4, group_size = 64 },
                [Feed + "gate_up_proj"] = new { bits = 4, group_size = 64 }
            }
        });
        Add(Attention + "o_proj", 128, 16, 2);
        Add(Attention + "qkv_proj", 96, 16, 2);
        Add(Feed + "gate_up_proj", 512, 16, 2);
        JoinedProjections.Expand(entries, description: config);
        foreach (var (stem, count, first) in new (string, int, int)[]
        {
            (Attention + "q_proj", 64, 0), (Attention + "k_proj", 16, 64), (Attention + "v_proj", 16, 80),
            (Feed + "gate_proj", 256, 0), (Feed + "up_proj", 256, 256)
        })
        {
            var weight = entries[stem + ".weight"];
            var (logical, packing) = GroupedPacking.ReadRows(config, weight, entries);
            Assert.Equal(new long[] { count, 128 }, logical.Dimensions);
            Assert.Equal(4, packing.Bits);
            Assert.Equal(64, packing.GroupSize);
            Assert.Equal(64L * first, weight.Offset);
            Assert.Equal(4L * first, entries[stem + ".biases"].Offset);
            Assert.Equal(4L * first, entries[stem + ".scales"].Offset);
            Assert.Equal(2L * first, entries[stem + ".bias"].Offset);
        }

        void Add(string stem, int rows, int columns, int groups)
        {
            AddPart("weight", "U32", columns * 4, [rows, columns]);
            AddPart("bias", "F16", 2, [rows]);
            AddPart("scales", "F16", groups * 2, [rows, groups]);
            AddPart("biases", "F16", groups * 2, [rows, groups]);
            void AddPart(string suffix, string dtype, int stride, long[] dims)
            {
                string key = stem + "." + suffix;
                entries.Add(key, new(key, key + ".safetensors", 0, rows * stride, dtype, dims));
            }
        }
    }

    [Fact]
    public void AmbiguousOrMisalignedRowsFailBeforeAnyDownload()
    {
        WeightSlice packed = new(Attention + "qkv_proj.weight", "a", 16, 2048, "F16", [64, 16]);
        WeightSlice query = new(Attention + "q_proj.weight", "b", 16, 1024, "F16", [32, 16]);
        Assert.Throws<InvalidDataException>(() => JoinedProjections.Expand([packed, query], 32));
        Assert.Throws<InvalidDataException>(() => JoinedProjections.Expand([packed], 31));
        Assert.Throws<InvalidDataException>(() => JoinedProjections.Expand([packed], 64));
        Assert.Throws<InvalidDataException>(() => JoinedProjections.Expand([packed with { Length = 2047 }], 32));
        Assert.Throws<InvalidDataException>(() => JoinedProjections.Expand([packed with { Offset = long.MaxValue }], 32));
        Assert.Throws<InvalidDataException>(() => JoinedProjections.Expand([packed]));
        Assert.Throws<InvalidDataException>(() => JoinedProjections.Expand(
            [packed with { Name = Feed + "gate_up_proj.weight", Dimensions = [63, 16] }]));
    }
}
