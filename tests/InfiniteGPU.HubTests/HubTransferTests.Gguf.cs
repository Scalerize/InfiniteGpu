using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Compute.Storage;
using Xunit;

namespace InfiniteGPU.HubTests;

public sealed partial class HubTransferTests
{
    private static byte[] GgufFile(string architecture = "llama", int gap = 0,
        int volume = -1, bool metadataOnly = false, int? declaredVolume = null,
        IReadOnlyDictionary<string, object>? metadata = null, bool pairScore = false,
        int? shortFactors = null, int? longFactors = null, int width = 32)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, true);
        var tensors = new List<(string Name, int Columns, int Rows, long Offset)>();
        long total = 0;
        string[] words = ["[PAD]", "[UNK]", "[CLS]", "[SEP]", "[MASK]", "▁work", "er"];
        if (architecture == "bert")
        {
            Add("token_embd.weight", width, words.Length);
            Add("position_embd.weight", width, 32);
            Add("token_embd_norm.weight", width);
            Add("token_embd_norm.bias", width);
            for (int i = 0; i < 4; i++)
            {
                foreach (string key in new[] { "attn_q", "attn_k", "attn_v", "attn_output", "ffn_up", "ffn_down" })
                    Add($"blk.{i}.{key}.weight", width, width);
                foreach (string key in new[] { "attn_output_norm", "layer_output_norm" })
                {
                    Add($"blk.{i}.{key}.weight", width);
                    Add($"blk.{i}.{key}.bias", width);
                }
            }
            if (pairScore)
            {
                Add("cls.output.weight", width);
                Add("cls.output.bias", 1);
            }
        }
        else
        {
            Add("token_embd.weight", width, 4);
            Add("output_norm.weight", width);
            for (int i = 0; i < 4; ++i)
            {
                if (architecture == "qwen35")
                {
                    Add($"blk.{i}.attn_norm.weight", width);
                    Add($"blk.{i}.post_attention_norm.weight", width);
                    foreach (string key in new[] { "ffn_gate", "ffn_up", "ffn_down" })
                        Add($"blk.{i}.{key}.weight", width, width);
                    if (i == 0)
                    {
                        Add("blk.0.attn_qkv_gate.weight", width, 384);
                        Add("blk.0.ssm_beta_alpha.weight", width, 8);
                        Add("blk.0.ssm_conv1d.weight", 4, 256);
                        Add("blk.0.ssm_a", 4);
                        Add("blk.0.ssm_dt.bias", 4);
                        Add("blk.0.ssm_norm.weight", 32);
                        Add("blk.0.ssm_out.weight", 128, width);
                    }
                    else
                    {
                        foreach (string key in new[] { "attn_q_norm", "attn_k_norm" })
                            Add($"blk.{i}.{key}.weight", width / 4);
                        Add($"blk.{i}.attn_q.weight", width, 2 * width);
                        foreach (string key in new[] { "attn_k", "attn_v", "attn_output" })
                            Add($"blk.{i}.{key}.weight", width, width);
                    }
                    continue;
                }
                foreach (var key in new[] { "attn_norm", "ffn_norm" }) Add($"blk.{i}.{key}.weight", width);
                if (architecture is "gemma2" or "gemma3")
                    foreach (var key in new[] { "post_attention_norm", "post_ffw_norm" }) Add($"blk.{i}.{key}.weight", width);
                if (architecture == "gemma3")
                    foreach (var key in new[] { "attn_q_norm", "attn_k_norm" }) Add($"blk.{i}.{key}.weight", width / 4);
                if (architecture == "phi3")
                {
                    Add($"blk.{i}.attn_qkv.weight", width, 3 * width);
                    Add($"blk.{i}.attn_output.weight", width, width);
                    Add($"blk.{i}.ffn_up.weight", width, 2 * width);
                    Add($"blk.{i}.ffn_down.weight", width, width);
                    continue;
                }
                foreach (var key in new[] { "attn_q", "attn_k", "attn_v", "attn_output", "ffn_gate", "ffn_up", "ffn_down" })
                    Add($"blk.{i}.{key}.weight", width, width);
            }
        }
        if (longFactors != null) Add("rope_factors_long.weight", longFactors.Value);
        if (shortFactors != null) Add("rope_factors_short.weight", shortFactors.Value);
        int all = tensors.Count;
        if (volume >= 0)
        {
            int target = volume - (metadataOnly ? 1 : 0);
            var original = tensors.ToArray();
            tensors.Clear();
            total = 0;
            foreach (var t in original)
            {
                bool first = t.Name == "token_embd.weight" || t.Name.StartsWith("blk.0.") || t.Name.StartsWith("blk.1.");
                if ((first ? 0 : 1) == target) Add(t.Name, t.Columns, t.Rows);
            }
        }
        writer.Write(0x46554747);
        writer.Write(3);
        writer.Write((long)tensors.Count);
        writer.Write((volume < 0 ? 11L : volume == 0 ? 14L : 3L) + (volume <= 0 ? metadata?.Count ?? 0 : 0));
        if (volume >= 0)
        {
            Int("split.no", declaredVolume ?? volume);
            Int("split.count", metadataOnly ? 3 : 2);
            Int("split.tensors.count", all);
        }
        if (volume <= 0)
        {
            Text("general.architecture", architecture);
            Int(architecture + ".block_count", 4);
            Int(architecture + ".context_length", 32);
            Int(architecture + ".embedding_length", width);
            Int(architecture + ".attention.head_count", 4);
            Int(architecture + ".feed_forward_length", width);
            if (architecture == "bert")
            {
                Text("tokenizer.ggml.model", "bert");
                Int("tokenizer.ggml.unknown_token_id", 1);
                Int("tokenizer.ggml.seperator_token_id", 3);
                Int("tokenizer.ggml.padding_token_id", 0);
                ArrayOf("tokenizer.ggml.tokens", words);
            }
            else
            {
                Text("tokenizer.ggml.model", "gpt2");
                Text("tokenizer.ggml.pre", "gpt-2");
                Int("tokenizer.ggml.eos_token_id", 0);
                ArrayOf("tokenizer.ggml.tokens", ["<end>", "a", "b", "ab"]);
                ArrayOf("tokenizer.ggml.merges", ["a b"]);
            }
            if (metadata != null)
                foreach (var (key, value) in metadata)
                {
                    Write(architecture + "." + key);
                    switch (value)
                    {
                        case int i: writer.Write(4); writer.Write(i); break;
                        case float f: writer.Write(6); writer.Write(f); break;
                        case string s: writer.Write(8); Write(s); break;
                        case byte[] sliding:
                            writer.Write(9); writer.Write(7); writer.Write(sliding.LongLength); writer.Write(sliding);
                            break;
                        default: throw new InvalidDataException(key);
                    }
                }
        }
        foreach (var (name, columns, rows, offset) in tensors.AsEnumerable().Reverse())
        {
            Write(name);
            writer.Write(rows == 0 ? 1 : 2);
            writer.Write((long)columns);
            if (rows > 0) writer.Write((long)rows);
            writer.Write((uint)(rows == 0 || columns < 32 ? GgmlType.F32 : GgmlType.Q4_0));
            writer.Write(offset);
        }
        while (buffer.Length % 32 != 0) writer.Write((byte)0);
        byte[] values = new byte[total];
        new Random(792).NextBytes(values);
        foreach (var t in tensors.Where(t => RotaryWeights.Includes(t.Name)))
            for (int i = 0; i < t.Columns; i++)
                BitConverter.TryWriteBytes(values.AsSpan((int)t.Offset + 4 * i), t.Name.Contains("short") ? 1f + i : 5f + i);
        writer.Write(values);
        return buffer.ToArray();

        void Add(string name, int columns, int rows = 0)
        {
            tensors.Add((name, columns, rows, total));
            total += rows == 0 ? columns * 4 : columns < 32 ? rows * columns * 4 : rows * (columns / 32) * 18;
            total = (total + 31) / 32 * 32 + gap;
        }
        void Write(string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            writer.Write((long)bytes.Length);
            writer.Write(bytes);
        }
        void Text(string key, string value) { Write(key); writer.Write(8); Write(value); }
        void Int(string key, int value) { Write(key); writer.Write(4); writer.Write(value); }
        void ArrayOf(string key, string[] items)
        {
            Write(key); writer.Write(9); writer.Write(8); writer.Write((long)items.Length);
            foreach (string item in items) Write(item);
        }
    }

    [Theory]
    [InlineData("llama", false)]
    [InlineData("phi3", false)]
    [InlineData("phi3", true)]
    public async Task GgufUsesOnlyPinnedMetadataAndTheAssignedQuantizedIntervals(string architecture, bool factors)
    {
        int extra = factors ? 2 : 0;
        byte[] data = factors ? GgufWithFactors() : GgufFile(architecture, gap: 32);
        string revision = new('c', 40);
        var handler = new Handler((req, _, _) =>
        {
            if (req.RequestUri!.AbsolutePath.StartsWith("/api/", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new
                    {
                        sha = revision, siblings = new[]
                        {
                            new { rfilename = "models/renamed.Q4_K_M.gguf", size = data.Length },
                            new { rfilename = "models/nope.gguf", size = data.Length }
                        }
                    })
                });
            Assert.Equal($"/local/alias/resolve/{revision}/models/renamed.Q4_K_M.gguf", req.RequestUri.AbsolutePath);
            return Task.FromResult(Slice(req, data));
        });
        using var hub = new HubClient(handler);
        var model = await hub.ResolveAsync("local/alias/models", revision, default);
        var src = Assert.IsType<GgufSource>(model.Gguf);
        Assert.Equal(architecture == "phi3" ? 12 : 0, src.ExtraViews);
        Assert.Equal(38 + extra, src.Count + src.ExtraViews);
        Assert.Throws<InvalidDataException>(() => (model with { Gguf = src with { ExtraViews = 1 } }).Validate());
        model = JsonSerializer.Deserialize<HubRevision>(JsonSerializer.Serialize(model))!;
        model.Validate();
        Assert.Equal(model.Config.Shape, (await hub.ResolveAsync("local/alias/models/renamed.Q4_K_M.gguf", revision, default)).Config.Shape);
        Assert.All(handler.Requests, r => Assert.True(r.To < src.DataOffset));
        handler.Requests.Clear();
        var job = new Workload(16, 8, ReturnToEmbedding: true) { StreamWeights = true };
        var stage = new StageDefinition(model.Config, job, new(1, 2));
        var manifest = await hub.ReadManifestAsync(model, stage, default);
        Assert.Equal((src.TableOffset, src.DataOffset - 1), Assert.Single(handler.Requests));
        Assert.Equal(18 + extra, manifest.Weights.Length);
        Assert.Equal(extra, manifest.Weights.Count(w => RotaryWeights.Includes(w.Slice.Name)));
        Assert.All(manifest.Weights, w => Assert.True(w.Slice.Name.StartsWith("model.layers.1.", StringComparison.Ordinal)
            || w.Slice.Name.StartsWith("model.layers.2.", StringComparison.Ordinal) || RotaryWeights.Includes(w.Slice.Name)));
        handler.Requests.Clear();
        using var cache = new TensorCache(_directory, Memory);
        var cold = await cache.FetchAsync(hub, manifest, Memory, default);
        Assert.Equal(PipelinePlanner.StoredBytes(model.Config.Shape, job, stage.Layers), cold.DownloadedBytes);
        Assert.Equal(cold.DownloadedBytes, handler.Requests.Sum(r => r.To - r.From + 1));
        AssertContents(cache, manifest, data);
        handler.Requests.Clear();
        var warm = await cache.FetchAsync(hub, manifest, Memory, default);
        Assert.Equal(0, warm.DownloadedBytes);
        Assert.Empty(handler.Requests);
        var json = await hub.TokenizerAsync(model, default);
        Assert.Equal((0L, src.DataOffset - 1), Assert.Single(handler.Requests));
        using var vocabulary = JsonDocument.Parse(json);
        Assert.Equal(3, vocabulary.RootElement.GetProperty("model").GetProperty("vocab").GetProperty("ab").GetInt32());
        Assert.Equal(model.VocabularyBytes, json.Length);
        Assert.Throws<InvalidDataException>(() => (model with { Gguf = src with { Remote = "../x.gguf" } }).Validate());
        Assert.Throws<InvalidDataException>(() => (model with { Gguf = src with { DataOffset = long.MaxValue } }).Validate());
    }

    [Fact]
    public async Task GgufMalformedHeaderCannotReadThePayloadOrLoadAnUnknownGraph()
    {
        byte[] data = GgufFile("unknown");
        async Task<GgufHeader> Probe(int max) => await GgufHeader.ReadAsync(data.Length, max, false,
            GgufSource.View(data, 0), default);
        var header = await Probe(data.Length);
        Assert.Throws<NotSupportedException>(() => GgufDecoder.Bind(header));
        await Assert.ThrowsAsync<InvalidDataException>(() => Probe(checked((int)header.TableOffset - 1)));
        data[0] = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => Probe(data.Length));
    }
}
