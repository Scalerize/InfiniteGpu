namespace InfiniteGPU.Compute.Planning;

/// <summary>Both forms describe the same projection roles in a local attention layer.</summary>
public readonly record struct WindowProjectionNames(bool Direct)
{
    public string Query => Direct ? "attention.q_proj" : "attention.self.query";
    public string Key => Direct ? "attention.k_proj" : "attention.self.key";
    public string Value => Direct ? "attention.v_proj" : "attention.self.value";
    public string Output => Direct ? "attention.o_proj" : "attention.output.dense";
    public string Relative => Direct ? "attention.relative_position_bias." : "attention.self.";
    public string Expand => Direct ? "mlp.fc1" : "intermediate.dense";
    public string Contract => Direct ? "mlp.fc2" : "output.dense";
}
