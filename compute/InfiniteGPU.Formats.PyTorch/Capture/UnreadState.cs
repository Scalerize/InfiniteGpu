using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Operators;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UnreadParameter(string Name, string Node);

/// <summary>Temporary parameters created by an installed library must have no consumer in the exported program.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UnreadState(int Version, string Method, UnreadParameter[] Parameters)
{
    internal void Validate(CaptureManifest proof)
    {
        if (Version != 1 || Method != "fx-liveness" || Parameters is not { Length: > 0 and <= 128 } ||
            proof.Mode != "inference" || proof.Source.Kind != "transformers" || proof.Source.Resolution != null ||
            proof.Capture is not { Nodes: { Length: > 0 } nodes, Objective: null, Pipeline: null } ||
            proof.ExternalWeights is not { Length: > 0 } physical)
            throw Invalid();

        var available = proof.Parameters.Where(p => p is { Persistent: true, Aliases.Length: 0 } &&
                p.Dtype is "float16" or "bfloat16" or "float32" or "float64")
            .Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        available.ExceptWith(physical.Select(p => p.Name));
        if (proof.Capture.WeightConversions != null)
            foreach (var conversion in proof.Capture.WeightConversions) available.ExceptWith(conversion.Targets);

        var unread = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (node is { Op: "placeholder", Inputs.Length: 0 }) unread.Add(node.Id);
            foreach (var input in node.Inputs) unread.Remove(input);
        }
        foreach (var parameter in Parameters)
            if (parameter == null || !available.Remove(parameter.Name) || !unread.Remove(parameter.Node))
                throw Invalid();
    }

    private static InvalidDataException Invalid() =>
        new("A missing parameter must be unused by the entire inference graph.");
}
