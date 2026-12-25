namespace InfiniteGPU.Compute.Planning;

public enum ImageFeedForward
{
    Dense,
    UpDown,
    Gated,
    Packed
}

public sealed record LearnedImageGrid(int Rows, int Columns, bool Antialias);
public sealed record ImageClassificationHead(int Classes, bool PoolPatches);

/// <summary>Projection names follow the tensor roles. Split and packed gates may be used
/// independently of the position encoding or the attention naming convention.</summary>
public readonly record struct ImageProjectionNames(ImageFeedForward FeedForward, bool Nested)
{
    public string Query => Nested ? "attention.query" : "q_proj";
    public string Key => Nested ? "attention.key" : "k_proj";
    public string Value => Nested ? "attention.value" : "v_proj";
    public string Output => Nested ? "output.dense" : "o_proj";
    public string Expand => FeedForward switch
    {
        ImageFeedForward.Dense => "fc1",
        ImageFeedForward.Packed => "weights_in",
        _ => "up_proj"
    };
    public string Contract => FeedForward switch
    {
        ImageFeedForward.Dense => "fc2",
        ImageFeedForward.Packed => "weights_out",
        _ => "down_proj"
    };
    public bool Gated => FeedForward is ImageFeedForward.Gated or ImageFeedForward.Packed;
}
