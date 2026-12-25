using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public static partial class WeightLayout
{
    internal static IEnumerable<TensorShape> HybridCodes(HybridFeedbackGeometry head)
    {
        var model = head.Codes;
        string root = head.Prefix + "depth_decoder.";
        foreach (var t in HybridCodeParameters(model, head.Prefix)) yield return t;
        for (int i = 0; i < model.Depth.Layers; i++)
            foreach (var t in HybridBlock(model.Depth, root + $"model.layers.{i}.", i)) yield return t;
        yield return new(root + "model.embedding_norm.weight", [model.Depth.Width]);
    }

    internal static IEnumerable<TensorShape> HybridCodeParameters(HybridCodeGeometry model, string prefix)
    {
        int books = model.Codebooks, width = model.Depth.Width;
        string root = prefix + "depth_decoder.";
        yield return new(prefix + "codebook_embedding.weight", [(long)books * model.CodebookSize, model.TextWidth]);
        yield return new(root + "depth_linear.weight", [(long)books * width, model.TextWidth]);
        yield return new(root + "depth_linear.bias", [(long)books * width]);
        yield return new(root + "mask_embedding", [width]);
        for (int i = 0; i < books; i++)
        {
            string book = root + $"depth_embeddings.{i}.";
            yield return new(book + "embedding.weight", [model.CodebookSize, width]);
            yield return new(book + "embedding_norm.weight", [width]);
        }
    }
}
