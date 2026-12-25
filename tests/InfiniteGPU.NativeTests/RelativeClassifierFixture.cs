using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Models;

/// <summary>Reuse a real relative-position generation checkpoint with a test-only untrained classification head.</summary>
internal static class RelativeClassifierFixture
{
    internal static string Attach(string source, string destination)
    {
        var config = JsonNode.Parse(File.ReadAllBytes(Path.Combine(source, "config.json")))!.AsObject();
        config.Remove("architectures");
        config["model_type"] = "relative-transformer";
        config["label2id"] = JsonSerializer.SerializeToNode(new { neutral = 0, entailment = 1, contradiction = 2 });
        File.WriteAllText(Path.Combine(destination, "config.json"), config.ToJsonString());
        File.Copy(Path.Combine(source, "tokenizer.json"), Path.Combine(destination, "tokenizer.json"));
        var archive = new SafeTensorArchive(source);
        var dense = archive.Resolve("encoder.block.0.layer.0.SelfAttention.q.weight");
        var output = archive.Resolve("encoder.block.0.layer.0.SelfAttention.o.weight");
        int width = config["d_model"]!.GetValue<int>();
        if (dense.DType != "F32" || output.DType != "F32" ||
            !dense.Dimensions.AsSpan().SequenceEqual([(long)width, width]) ||
            !output.Dimensions.AsSpan().SequenceEqual([(long)width, width]))
            throw new InvalidDataException("This test needs square full-precision attention projections.");
        WeightSlice Rows(WeightSlice source, int rows, string projection) => source with
        {
            Name = "classification_head." + projection + ".weight",
            Dimensions = [rows, width],
            Length = checked((long)rows * width * sizeof(float))
        };
        // Preserve the original storage. The copied projection rows have no semantic meaning as label logits.
        var tensors = archive.Tensors.Select(t => t with { Name = "transformer." + t.Name })
            .Append(Rows(dense, width, "dense")).Append(Rows(output, 3, "out_proj")).ToArray();
        LocalCheckpoint.Write(destination, tensors);
        Console.WriteLine("Fixture with a real relative-position backbone and synthetic head, for numerical checks only.");
        return destination;
    }
}
