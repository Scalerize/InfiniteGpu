namespace InfiniteGPU.Compute.Planning;

/// <summary>Both channel-last encoders use the same operations. A self-contained stage
/// places the input projection in the first reduction instead of a separate embedding.</summary>
public readonly record struct DepthwiseKernels(bool Integrated)
{
    public string Stem => Integrated ? "stages.0.downsample_layers.0" : "embeddings.patch_embeddings";
    public string StemNorm => Integrated ? "stages.0.downsample_layers.1" : "embeddings.layernorm";
    public string Stages => Integrated ? "stages." : "encoder.stages.";
    public string Reduction => Integrated ? "downsample_layers." : "downsampling_layer.";
    public string Depthwise => Integrated ? "depthwise_conv" : "dwconv";
    public string LayerNorm => Integrated ? "layer_norm" : "layernorm";
    public string Expand => Integrated ? "pointwise_conv1" : "pwconv1";
    public string Project => Integrated ? "pointwise_conv2" : "pwconv2";
    public string Scale => Integrated ? "gamma" : "layer_scale_parameter";
}
