using InfiniteGPU.Compute.Cluster;

namespace InfiniteGPU.Compute.Planning;

/// <summary>A discrete output head replacing vocabulary projection. Its recurrent input is a sum of code embeddings.</summary>
public sealed record HybridFeedbackGeometry(HybridCodeGeometry Codes, string Prefix, int StartToken, int MaxFrames,
    int? Bos, int? ImageToken, int? VideoToken, int? AudioToken, MediaMarkers Markers, CodebookSampling Sampling)
{
    internal void Validate(HybridTextGeometry text)
    {
        if (Codes?.Depth is not { } depth || string.IsNullOrEmpty(depth.Operators) || depth.Operators.Any(op => op != 'f') ||
            depth.Axial || depth.Width < 1 || depth.Expansion < 1 || depth.Heads < 1 || depth.KeyValueHeads < 1 ||
            depth.Heads % depth.KeyValueHeads != 0 || depth.HeadWidth < 1 || depth.HeadWidth % 2 != 0 ||
            !double.IsFinite(depth.Epsilon) || depth.Epsilon is <= 0 or >= 1 ||
            !double.IsFinite(depth.Theta) || depth.Theta < 1 || !double.IsFinite(depth.RotaryFraction) ||
            depth.RotaryFraction is < 0 or > 1 || (long)depth.HeadWidth * depth.Heads > int.MaxValue ||
            Prefix == null || Prefix.Length > 0 && !Prefix.EndsWith('.') || Prefix.Any(char.IsControl) ||
            (uint)StartToken >= (uint)text.Vocabulary || MaxFrames < 1 || Markers == null ||
            Bos is { } bos && (uint)bos >= (uint)text.Vocabulary || Codes.TextWidth != text.Geometry.Width ||
            Codes.Codebooks < 1 || Codes.Codebooks > depth.Positions || Codes.CodebookSize < 2 ||
            (long)Codes.Codebooks * Math.Max(Codes.CodebookSize, depth.Width) > int.MaxValue ||
            Codes.Eos != Codes.CodebookSize - 1 || string.IsNullOrEmpty(Codes.Schedule))
            throw new InvalidDataException("Invalid codebook feedback geometry.");
        var passes = Codes.Passes();
        if (passes.Any(p => p < 1) || passes.Sum() != Codes.Codebooks)
            throw new InvalidDataException("Invalid depth schedule.");
        Sampling.Validate();
    }

    internal long Workspace(int frames) => HybridPipeline.CodeWorkspace(Codes, frames);
}
