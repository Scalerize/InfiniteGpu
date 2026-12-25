using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WordPieceEncoderReadsOnlyItsOwnQuantizedRows(bool pairScore)
    {
        byte[] file = GgufFile("bert", pairScore: pairScore);
        string revision = new('d', 40);
        var handler = new Handler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
                return Task.FromResult(ManifestReply(revision, file.Length));
            Assert.Equal($"/local/demo/resolve/{revision}/fixture.gguf", req.RequestUri.AbsolutePath);
            return Task.FromResult(Slice(req, file));
        });
        using var hub = new HubClient(handler);
        var model = await hub.InspectAsync("local/demo", revision, default);
        Assert.True(model.Supports("sentence-similarity"));
        Assert.Equal(!pairScore, model.Supports("feature-extraction"));
        Assert.False(model.Supports("text-generation"));
        Assert.Equal(file.Length, model.Bytes);
        Assert.Equal(file.Length, model.ForCatalog().Bytes);
        Assert.NotNull(model.Index);
        Assert.NotNull(model.Layout);
        long head = model.Index.Min(t => t.Offset);
        Assert.All(handler.Requests, r => Assert.True(r.To < head));
        var metadata = model.Files.Where(f => f.Embedded).ToArray();
        Assert.Equal(metadata.Sum(f => f.Bytes), model.Layout.MetadataBytes);
        using var tokenizer = JsonDocument.Parse(metadata.Single(f => f.Name == "tokenizer.json").Content!);
        var vocab = tokenizer.RootElement.GetProperty("model").GetProperty("vocab");
        Assert.Equal(5, vocab.GetProperty("work").GetInt32());
        Assert.Equal(6, vocab.GetProperty("##er").GetInt32());
        var network = model.Layout.Network;
        var planner = new DevicePlanner(model.Layout, 1, new long[network.Blocks], [], 0, 0);
        var stages = planner.Plan(0, network.Blocks, network.Blocks, 2);
        Assert.Equal(pairScore ? 6 : 5, stages.Length);
        var seen = new HashSet<string>();
        foreach (var placement in stages)
        {
            var range = placement.Stage.Range;
            string directory = Directory.CreateDirectory(Path.Combine(_directory, range.Start.ToString())).FullName;
            handler.Requests.Clear();
            var expected = model.Index.Where(w => network.Includes(w.Name, range)).ToArray();
            Assert.NotEmpty(expected);
            long downloaded = await hub.MaterializeAsync(model, range, new(), directory, default);
            long payload = expected.Sum(t => t.Length);
            Assert.Equal(payload, handler.Requests.Sum(r => r.To - r.From + 1));
            Assert.All(handler.Requests, r => Assert.True(r.From >= head));
            Assert.InRange(downloaded, payload, placement.Stage.DownloadBytes);
            var contents = new SafeTensorArchive(directory);
            Assert.Equal(expected.Length, contents.Tensors.Count);
            Assert.Equal(range.Start == 0 || range.End == network.Blocks, File.Exists(Path.Combine(directory, "tokenizer.json")));
            foreach (var tensor in contents.Tensors)
            {
                Assert.True(seen.Add(tensor.Name));
                var original = Assert.Single(expected, w => w.Name == tensor.Name);
                Assert.Equal(original.Ggml, tensor.Ggml);
                Assert.Equal(original.Dimensions, tensor.Dimensions);
                Assert.Equal(file.AsSpan((int)original.Offset, (int)original.Length).ToArray(), Read(tensor));
                if (tensor.Ggml != null)
                {
                    Assert.Equal(GgmlType.Q4_0, tensor.Ggml);
                    Assert.Equal(32, GgmlRows.Logical(tensor).Dimensions[1]);
                }
            }
        }
        Assert.Equal(model.Index.Length, seen.Count);

        static byte[] Read(WeightSlice tensor)
        {
            using var stream = File.OpenRead(tensor.File);
            stream.Position = tensor.Offset;
            var bytes = new byte[checked((int)tensor.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidWordPieceControlsOrCollisionsFailDuringInspection(bool collision)
    {
        var file = GgufFile("bert");
        if (collision)
        {
            // Two different IDs cannot use the same normalized token.
            int offset = file.AsSpan().IndexOf(Encoding.UTF8.GetBytes("[SEP]"));
            Encoding.UTF8.GetBytes("[CLS]").CopyTo(file.AsSpan(offset));
        }
        else
        {
            byte[] key = Encoding.UTF8.GetBytes("tokenizer.ggml.seperator_token_id");
            int offset = file.AsSpan().IndexOf(key) + key.Length + sizeof(int);
            file[offset] = 2;
        }
        using var hub = new HubClient(new Handler((req, _, _) => Task.FromResult(
            req.RequestUri!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal)
                ? ManifestReply(new string('e', 40), file.Length) : Slice(req, file))));
        await Assert.ThrowsAsync<InvalidDataException>(() => hub.InspectAsync("local/demo", new string('e', 40), default));
    }
}
