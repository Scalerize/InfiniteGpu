namespace InfiniteGPU.Compute.Models;

/// <summary>Tensor roles are shared by inspection and execution, including both published naming conventions.</summary>
public readonly record struct PyramidNames(string Root, bool Grouped)
{
    public string Patch(int level) => Root + (Grouped ? $"stages.{level}.patch_embeddings" : $"encoder.patch_embeddings.{level}");
    public string Norm(int level) => Root + (Grouped ? $"stages.{level}.layer_norm" : $"encoder.layer_norm.{level}");
    public string Layer(int level) => Root + (Grouped ? $"stages.{level}.blocks." : $"encoder.block.{level}.");
    public string Projection(int level) => (Grouped ? "decode_head.linear_projections." : "decode_head.linear_c.") + level + ".proj";
    public string Query => Grouped ? ".attention.q_proj" : ".attention.self.query";
    public string Key => Grouped ? ".attention.k_proj" : ".attention.self.key";
    public string Value => Grouped ? ".attention.v_proj" : ".attention.self.value";
    public string Output => Grouped ? ".attention.o_proj" : ".attention.output.dense";
    public string FirstNorm => Grouped ? ".layernorm_before" : ".layer_norm_1";
    public string SecondNorm => Grouped ? ".layernorm_after" : ".layer_norm_2";
    public string Expand => Grouped ? ".mlp.fc1" : ".mlp.dense1";
    public string Reduce => Grouped ? ".mlp.fc2" : ".mlp.dense2";
    public string Shrink => Grouped ? ".attention.sequence_reduction.sequence_reduction" : ".attention.self.sr";
    public string ShrinkNorm => Grouped ? ".attention.sequence_reduction.layer_norm" : ".attention.self.layer_norm";
    public const string Spatial = ".mlp.dwconv.dwconv";
}
