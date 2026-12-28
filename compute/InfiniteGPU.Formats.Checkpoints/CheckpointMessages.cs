namespace InfiniteGPU.Compute.Models;

internal static class CheckpointMessages
{
    public const string MissingTokenizer = "The model needs a tokenizer. Choose a repository with the tokenizer files.";
    public const string Missing = "This repository contains weights without a model description. Choose a model with a configuration or an ONNX graph.";
    public const string Incomplete = "The model description and its weights do not match. Choose a complete checkpoint.";
}
