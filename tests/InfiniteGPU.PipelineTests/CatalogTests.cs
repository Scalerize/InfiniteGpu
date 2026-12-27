using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

internal static class CatalogTests
{
    internal static void Run()
    {
        int cases = 0;
        var random = new Random(79);
        foreach (int depth in new[] { 1, 2, 4, 6, 12, 24, 31, 48, 96 })
        foreach (int width in new[] { 12, 384, 768, 2048 })
        {
            string root = "encoder_" + random.Next() + ".";
            string type = "private_model_" + random.Next();
            var config = JsonSerializer.SerializeToElement(new { model_type = type, num_attention_heads = 4,
                layer_norm_eps = 1e-12, hidden_act = "gelu" });
            var tensors = new List<WeightSlice>
            {
                Weight(root + "embeddings.word_embeddings.weight", 30000, width),
                Weight(root + "embeddings.position_embeddings.weight", 512, width),
                Weight(root + "embeddings.token_type_embeddings.weight", 2, width),
                Weight(root + "embeddings.LayerNorm.weight", width),
                Weight(root + "pooler.dense.weight", width, width)
            };
            for (int i = 0; i < depth; i++)
            {
                string layer = root + $"encoder.layer.{i}.";
                foreach (string key in new[] { "query", "key", "value" })
                    tensors.Add(Weight(layer + $"attention.self.{key}.weight", width, width));
                tensors.Add(Weight(layer + "attention.output.dense.weight", width, width));
                tensors.Add(Weight(layer + "attention.output.LayerNorm.weight", width));
                tensors.Add(Weight(layer + "intermediate.dense.weight", width * 4, width));
                tensors.Add(Weight(layer + "output.dense.weight", width, width * 4));
                tensors.Add(Weight(layer + "output.LayerNorm.weight", width));
            }
            var bound = TensorSchema.Bind(config, tensors);
            Require(bound.Program.Supports("feature-extraction") && !bound.Program.Supports("question-answering"));
            Require(bound.Network.Layers == depth && bound.Network.Width == width);
            Require(bound.Network.Measure(tensors, 0).Blocks.Length == depth + 2);
            Require(bound.ResolvedConfig != null && TensorSchema.Bind(JsonSerializer.Deserialize<JsonElement>(bound.ResolvedConfig!), tensors)
                .ResolvedConfig == null);
            tensors.Add(Weight("qa_outputs.weight", 2, width));
            Require(TensorSchema.Bind(config, tensors).Program.Supports("question-answering"));
            tensors.Add(Weight("cls.predictions.transform.dense.weight", width, width));
            Rejected(() => TensorSchema.Bind(config, tensors), TensorProgram.Incomplete);
            tensors.Add(Weight("cls.predictions.transform.LayerNorm.weight", width));
            var withMask = TensorSchema.Bind(config, tensors);
            Require(withMask.Program.Supports("fill-mask"));
            var masked = withMask.Network;
            var vocabulary = tensors[0];
            Require(masked.Includes(vocabulary.Name, new(0, 1)) &&
                !masked.Includes(vocabulary.Name, new(1, depth)) &&
                masked.Includes(vocabulary.Name, new(depth + 1, 1)));
            var layout = masked.Measure(tensors, 0);
            long bytes = tensors.Sum(t => t.Length);
            var whole = PipelinePlanner.PlaceBlocks(layout, 0, bytes, 0, 3, new long[depth + 2]);
            Require(whole.Length == 1 && whole[0].MemoryBytes == bytes && whole[0].DownloadBytes == bytes);
            var split = PipelinePlanner.PlaceBlocks(layout, 0, bytes, 3, 3, new long[depth + 2], true);
            Require(split.Sum(p => p.DownloadBytes) == bytes + vocabulary.Length);
            Require(split.All(p => p.DownloadBytes == tensors.Where(t => masked.Includes(t.Name, p.Range)).Sum(t => t.Length)));
            tensors.Add(Weight("cls.predictions.decoder.weight", 30000, width));
            Require(!TensorSchema.Bind(config, tensors).Network.Includes(vocabulary.Name, new(depth + 1, 1)));
            tensors.RemoveAll(t => t.Name == root + $"encoder.layer.{depth - 1}.attention.self.key.weight");
            Rejected(() => TensorSchema.Bind(config, tensors), TensorProgram.Incomplete);
            cases += 13;
        }
        foreach (int groups in new[] { 1, 3, 5, 9 })
        {
            var names = new List<string>();
            int[] depth = Enumerable.Range(0, groups).Select(_ => random.Next(1, 25)).ToArray();
            for (int i = 0; i < groups; i++)
            for (int b = 0; b < depth[i]; b++)
            for (int k = 1; k <= 2 + i % 2; k++)
                names.Add($"{ResidualTopology.Backbone}layer{i + 1}.{b}.conv{k}.weight");
            Require(ResidualTopology.GroupCount(names) == groups);
            for (int i = 0; i < groups; i++)
                Require(ResidualTopology.ReadGroup(names, i) == (depth[i], i % 2 == 1));
            cases += groups + 1;
        }
        Rejected(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(new { }), [Weight("a", 16)]), TensorProgram.Missing);
        Rejected(() => TensorSchema.Bind(JsonSerializer.SerializeToElement(new { model_type = "bert" }),
            [Weight("different_operation", 16, 16)]), TensorProgram.Unknown);
        Console.WriteLine($"PASS {cases + 2} structural model, head, depth and invalid description checks.");
    }

    private static WeightSlice Weight(string name, params long[] shape) =>
        new(name, "model.safetensors", 0, shape.Aggregate(4L, (n, d) => checked(n * d)), "F32", shape);

    private static void Rejected(Action action, string reason)
    {
        try { action(); }
        catch (NotSupportedException ex) when (ex.Message == reason) { return; }
        throw new InvalidOperationException("Accepted an invalid tensor topology.");
    }

    private static void Require(bool ok)
    {
        if (!ok) throw new InvalidOperationException("Unexpected checkpoint binding.");
    }
}
