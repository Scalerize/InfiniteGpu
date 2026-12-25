using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Tensor namespaces of a dense decoder embedded in a larger checkpoint.</summary>
public sealed record DecoderTower(string Root, string Head)
{
    internal void Validate(TransformerShape model)
    {
        if (model.Absolute != null || model.Delta != null || model.Hybrid != null || model.Gated != null ||
            model.Storage?.IsGguf == true || !ValidPrefix(Root) || string.IsNullOrEmpty(Head) ||
            !Head.EndsWith(WeightLayout.Output, StringComparison.Ordinal) || !ValidPrefix(Head[..^WeightLayout.Output.Length]))
            throw new InvalidDataException(TensorProgram.Incomplete);

        static bool ValidPrefix(string value) => value != null && (value.Length == 0 ||
            value.EndsWith('.') && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.'));
    }
}
