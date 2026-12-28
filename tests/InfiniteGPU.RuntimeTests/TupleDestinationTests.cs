using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using Xunit;

namespace InfiniteGPU.RuntimeTests;

public sealed class TupleDestinationTests
{
    [Theory]
    [InlineData("_embedding_bag", "out", "", OperationKind.EmbeddingBag)]
    [InlineData("_embedding_bag_forward_only", "out", "", OperationKind.EmbeddingBag)]
    [InlineData("median", "dim_values", "dim", OperationKind.OrderStatistics)]
    [InlineData("nanmedian", "dim_values", "dim", OperationKind.OrderStatistics)]
    [InlineData("kthvalue", "values", "", OperationKind.OrderStatistics)]
    [InlineData("cummax", "out", "", OperationKind.CumulativeExtrema)]
    [InlineData("cummin", "out", "", OperationKind.CumulativeExtrema)]
    [InlineData("adaptive_max_pool2d", "out", "", OperationKind.IndexedMaxPool)]
    [InlineData("adaptive_max_pool3d", "out", "", OperationKind.IndexedMaxPool)]
    [InlineData("max_pool2d_with_indices", "out", "", OperationKind.IndexedMaxPool)]
    [InlineData("max_pool3d_with_indices", "out", "", OperationKind.IndexedMaxPool)]
    [InlineData("_aminmax", "out", "", OperationKind.Extrema)]
    [InlineData("_aminmax", "dim_out", "dim", OperationKind.Extrema)]
    [InlineData("aminmax", "out", "", OperationKind.Extrema)]
    [InlineData("min", "dim_min", "dim", OperationKind.Extrema)]
    [InlineData("max", "dim_max", "dim", OperationKind.Extrema)]
    [InlineData("topk", "values", "", OperationKind.TopK)]
    [InlineData("sort", "values", "", OperationKind.TopK)]
    [InlineData("sort", "values_stable", "stable", OperationKind.TopK)]
    [InlineData("std_mean", "correction_out", "correction", OperationKind.StandardDeviation)]
    [InlineData("var_mean", "correction_out", "correction", OperationKind.Variance)]
    [InlineData("_weight_norm_interface", "out", "", OperationKind.WeightNormalization)]
    [InlineData("_weight_norm_interface_backward", "out", "", OperationKind.WeightNormalizationGradient)]
    [InlineData("native_layer_norm", "out", "", OperationKind.LayerNormalization)]
    [InlineData("native_layer_norm_backward", "out", "", OperationKind.LayerNormalizationGradient)]
    [InlineData("native_group_norm", "out", "", OperationKind.GroupNormalization)]
    [InlineData("native_batch_norm", "out", "", OperationKind.BatchNormalization)]
    [InlineData("_native_batch_norm_legit", "no_stats_out", "no_stats", OperationKind.BatchNormalization)]
    [InlineData("native_batch_norm_backward", "out", "", OperationKind.BatchNormalizationGradient)]
    [InlineData("native_group_norm_backward", "out", "", OperationKind.GroupNormalizationGradient)]
    [InlineData("nll_loss_forward", "output", "", OperationKind.NegativeLogLikelihoodLoss)]
    [InlineData("nll_loss2d_forward", "output", "", OperationKind.NegativeLogLikelihoodLoss)]
    [InlineData("_transform_bias_rescale_qkv", "out", "", OperationKind.AttentionProjection)]
    [InlineData("_native_multi_head_attention", "out", "", OperationKind.SelfAttention)]
    public void OnlyTheProvenPrivateEquivalentMayRun(string name, string destination, string source, OperationKind kind)
    {
        var mutation = AtenOperations.Resolve(name, destination)!;
        var pure = AtenOperations.Resolve(name, source)!;
        Assert.True(mutation.WritesState);
        Assert.True(AtenOperations.MayAliasInput(mutation));
        Assert.Equal(kind, AtenOperations.Kind(mutation));
        Assert.Equal(kind, AtenOperations.Kind(pure));
        Assert.Same(pure, AtenOperations.FunctionalEquivalent(mutation));
        Assert.Null(AtenOperations.FunctionalEquivalent(mutation with { }));
        Assert.Equal(mutation.Outputs.Length, mutation.Inputs.Count(port => port.Out));
        // A raw stateful schema is never executable. The FX boundary has to
        // prove ownership of every destination before substituting the pure call.
        Assert.Throws<NotSupportedException>(() => AtenOperations.Bind(mutation, [], new()));
    }
}
