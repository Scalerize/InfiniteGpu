using System;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>Bind the loss to the exported value, including non-tabular prediction tensors.</summary>
internal static class TrainingGoal
{
    internal static void Verify(CaptureManifest proof, TrainingObjective requested)
    {
        var target = proof.Capture?.Objective;
        var bundle = proof.TrainingArtifacts ?? throw Invalid();
        if (requested.Kind == "loss")
        {
            // The derivative graph preserves the public output. The optimizer graph can rename
            // that value and its own internal name is verified independently against the artifact.
            if (requested.Target != null ||
                target is not { Kind: null, Output: null, Target: null } || target.Loss != requested.Output ||
                !proof.Outputs.Any(p => p.Name == requested.Output && p is { Role: "loss", Shape.Length: 0 }))
                throw Invalid();
            return;
        }
        if (requested.Kind is not ("mse" or "crossEntropy") || string.IsNullOrEmpty(requested.Target) ||
            target == null || target.Loss != null || target.Kind != requested.Kind ||
            target.Output != requested.Output || target.Target != requested.Target)
            throw Invalid();
        var prediction = proof.Outputs.SingleOrDefault(p => p.Name == requested.Output && p.Role == "output");
        var labels = bundle.Inputs.SingleOrDefault(p => p.Name == requested.Target);
        if (prediction == null || prediction.Shape.Length < 1 || labels == null) throw Invalid();
        if (requested.Kind == "crossEntropy")
        {
            if (prediction.Shape.Length != 2 || prediction.Shape[1].Size is not >= 2 ||
                labels.Dtype != "int64" || labels.Shape.Length != 1 || labels.Shape[0] != prediction.Shape[0])
                throw Invalid();
        }
        else if (labels.Dtype != "float32" || !labels.Shape.AsSpan().SequenceEqual(prediction.Shape))
            throw Invalid();
        if (proof.Capture?.Head is { } head &&
            (prediction.Shape.Length != 2 || prediction.Shape[1].Size != head.Width)) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("The model output, loss or training labels changed.");
}
