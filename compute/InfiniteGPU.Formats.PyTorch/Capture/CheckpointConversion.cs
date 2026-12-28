using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Operators;

/// <summary>Provenance of a conversion between two installed checkpoint schemas.
/// The source never selects an executable, URL or unverified conversion script.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CheckpointConversion(int Version, string Method, string SourceClass, string SourceType,
    string TargetType, string Upstream, int Physical, int Logical)
{
    internal void Validate(CaptureManifest manifest)
    {
        if (Version != 1 || manifest.Source.Kind != "transformers" || manifest.Source.Resolution != null ||
            manifest.Mode != "inference" || manifest.Capture?.WeightConversions is not { Length: > 0 } changes ||
            manifest.ExternalWeights?.Length != Physical || manifest.Parameters.Length != Logical ||
            !MatchesSchema(manifest, changes))
            throw new InvalidDataException("The selected conversion does not describe this checkpoint.");
    }

    private bool MatchesSchema(CaptureManifest manifest, WeightConversion[] changes) =>
        Method switch
        {
            "timesfm2_5-original" => SourceClass == "TimesFmModelForPrediction" && SourceType == "timesfm" &&
                TargetType == "timesfm2_5" && Upstream == "f49b28caecaa62d8ada68f639d06aad8b2aea7b6" &&
                manifest.Source.ClassName == "TimesFm2_5ModelForPrediction" &&
                manifest.Capture?.TimeSeries is { Layout: "sequence" } &&
                manifest.Outputs[1].Shape[2].Size == 10 &&
                changes.Length <= 1024 && Physical == 12 + 11 * changes.Length && Logical == 12 + 13 * changes.Length &&
                VerifyProjections(manifest, changes),
            _ => false
        };

    // The pinned upstream conversion splits one [3H,H] tensor in Q,K,V order.
    // Generic weight validation has already proven ownership, dtype and element counts.
    private static bool VerifyProjections(CaptureManifest manifest, WeightConversion[] changes)
    {
        var parameters = manifest.Parameters.ToDictionary(p => p.Name, StringComparer.Ordinal);
        var weights = manifest.ExternalWeights!.ToDictionary(p => p.Name, StringComparer.Ordinal);
        long? width = null;
        for (int i = 0; i < changes.Length; ++i)
        {
            var change = changes[i];
            string prefix = FormattableString.Invariant($"model.layers.{i}.self_attn.");
            if (change.Operations is not ["Chunk"] || change.Sources is not [string fused] ||
                fused != FormattableString.Invariant($"stacked_xf.{i}.attn.qkv_proj.weight") ||
                weights[fused].Shape is not [long rows, long hidden] || hidden > long.MaxValue / 3 ||
                rows != 3 * hidden || width.HasValue && width.Value != hidden ||
                change.Targets is not [string q, string k, string v] ||
                q != prefix + "q_proj.weight" || k != prefix + "k_proj.weight" || v != prefix + "v_proj.weight")
                return false;
            width = hidden;
            foreach (string target in change.Targets)
                if (!parameters.TryGetValue(target, out var projection) || projection.Shape.Length != 2 ||
                    projection.Shape[0].Size != hidden || projection.Shape[1].Size != hidden) return false;
        }
        return true;
    }
}
