using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.HubTests;

// The dense and quantized fixtures have exactly the same learned coefficients. Write both
// directly in GGUF order so neither the model's role map nor its dequantizer supplies the oracle.
internal static class GgufExpertFixture
{
    internal static byte[] Create(string architecture, GgmlType encoding, bool dense = false,
        bool fused = false, int selected = 2)
    {
        var random = new Random(582);
        var block = GgmlBlock.For(encoding);
        int width = block.Elements, channels = 2 * width;
        const int count = 4;
        bool shared = architecture == "qwen2moe";
        bool norm = architecture == "qwen3moe";
        var entries = new List<(string Key, int[] Dimensions, GgmlType Type, long Offset)>();
        using var payload = new MemoryStream();
        string[] tokens = Enumerable.Range(0, 26).Select(n => ((char)('a' + n)).ToString()).Append("ab").ToArray();
        Add("token_embd.weight", width, tokens.Length);
        Add("output_norm.weight", width);
        for (int i = 0; i < 2; ++i)
        {
            string root = $"blk.{i}.";
            foreach (string key in new[] { "attn_norm", "ffn_norm" }) Add(root + key + ".weight", width);
            foreach (string key in new[] { "attn_q", "attn_k", "attn_v", "attn_output" })
            {
                Add(root + key + ".weight", width, width);
                if (shared && key != "attn_output") Add(root + key + ".bias", width);
            }
            if (norm)
            {
                Add(root + "attn_q_norm.weight", width / 4);
                Add(root + "attn_k_norm.weight", width / 4);
            }
            Add(root + "ffn_gate_inp.weight", width, count);
            if (fused) Add(root + "ffn_gate_up_exps.weight", width, 2 * channels, count);
            else
            {
                Add(root + "ffn_gate_exps.weight", width, channels, count);
                Add(root + "ffn_up_exps.weight", width, channels, count);
            }
            Add(root + "ffn_down_exps.weight", channels, width, count);
            if (!shared) continue;
            Add(root + "ffn_gate_inp_shexp.weight", width);
            foreach (string key in new[] { "ffn_gate_shexp", "ffn_up_shexp", "ffn_down_shexp" })
                Add(root + key + ".weight", width, width);
        }

        using var file = new MemoryStream();
        using var writer = new BinaryWriter(file, Encoding.UTF8, true);
        writer.Write(0x46554747);
        writer.Write(3);
        writer.Write((long)entries.Count);
        writer.Write(shared ? 15L : 14L);
        Text("general.architecture", architecture);
        Int("block_count", 2);
        Int("context_length", 128);
        Int("embedding_length", width);
        Int("attention.head_count", 4);
        Int("feed_forward_length", channels);
        Int("expert_count", count);
        Int("expert_used_count", selected);
        Int("expert_feed_forward_length", channels);
        if (shared) Int("expert_shared_feed_forward_length", width);
        String(architecture + ".expert_weights_scale");
        writer.Write(6);
        writer.Write(1.25f);
        Text("tokenizer.ggml.model", "gpt2");
        Text("tokenizer.ggml.pre", "gpt-2");
        Strings("tokenizer.ggml.tokens", tokens);
        Strings("tokenizer.ggml.merges", ["a b"]);
        foreach (var (name, dimensions, type, offset) in entries.AsEnumerable().Reverse())
        {
            String(name);
            writer.Write(dimensions.Length);
            foreach (int d in dimensions) writer.Write((long)d);
            writer.Write((uint)type);
            writer.Write(offset);
        }
        while (file.Position % 32 != 0) writer.Write((byte)0);
        payload.WriteTo(file);
        return file.ToArray();

        void Add(string name, params int[] dimensions)
        {
            bool expert = dimensions.Length == 3;
            entries.Add((name, dimensions, expert && !dense ? encoding : GgmlType.F32, payload.Position));
            var values = new float[dimensions.Aggregate(1, (a, b) => checked(a * b))];
            if (expert)
            {
                var data = new byte[values.Length / block.Elements * block.Bytes];
                for (int i = 0; i < data.Length / block.Bytes; ++i)
                    GgmlFixture.Pack(encoding, random, data.AsSpan(i * block.Bytes, block.Bytes),
                        values.AsSpan(i * block.Elements, block.Elements));
                if (!dense) payload.Write(data);
            }
            else if (name.EndsWith("_norm.weight", StringComparison.Ordinal)) Array.Fill(values, 1f);
            else for (int i = 0; i < values.Length; ++i) values[i] = (random.NextSingle() - 0.5f) * 0.1f;
            if (!expert || dense) payload.Write(MemoryMarshal.AsBytes(values.AsSpan()));
            while (payload.Position % 32 != 0) payload.WriteByte(0);
        }
        void String(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            writer.Write((long)bytes.Length);
            writer.Write(bytes);
        }
        void Int(string key, int value) { String(architecture + "." + key); writer.Write(4); writer.Write(value); }
        void Text(string key, string value) { String(key); writer.Write(8); String(value); }
        void Strings(string key, string[] items)
        {
            String(key);
            writer.Write(9);
            writer.Write(8);
            writer.Write((long)items.Length);
            foreach (string item in items) String(item);
        }
    }
}
