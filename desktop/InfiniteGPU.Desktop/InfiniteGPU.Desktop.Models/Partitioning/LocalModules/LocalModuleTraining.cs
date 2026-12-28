using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class LocalModuleBundle
{
    internal string Identity() => SnapshotIdentity.Complete(_files);

    private static void ValidateTraining(Request request, Training training, HashSet<string> names)
    {
        if (training.Inputs is { Length: > MaximumPorts } || training.Parameters is { Length: > MaximumPorts })
            throw Invalid();
        if (training.Frozen != null && (training.Frozen is not { Version: 1, Selection: "explicit" } ||
            training.Artifacts != "sgd" || request.Source.Weights != null || training.Parameters is not { Length: > 0 } ||
            training.Parameters.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 1024 || p.Any(char.IsControl)) ||
            training.Parameters.Distinct(StringComparer.Ordinal).Count() != training.Parameters.Length))
            throw Invalid();
        if (training.Objective != null)
        {
            if (training.Frozen == null || training.Loss != null ||
                training.Objective is not { Kind: "mse" or "crossEntropy", Loss: null, Output: { } output, Target: { } target } ||
                !request.Outputs.Contains(output) || !Port.IsMatch(target) || names.Contains(target))
                throw Invalid();
        }
        else if (training.Loss == null || !request.Outputs.Contains(training.Loss)) throw Invalid();
    }

    /// <summary>Bind the locally differentiated program to the exact code, inputs,
    /// dimensions, loss and requested derivatives reviewed in the native window.</summary>
    internal TrainingObjective TrainingObjective(CaptureManifest proof,
        CheckpointSnapshot? snapshot = null)
    {
        if (!PreparesTraining || RequiresCheckpoint != (snapshot != null) ||
            proof is not { Source.Kind: "module", Mode: "gradients", TrainingArtifacts: { Kind: "sgd" } training } ||
            proof.Source.Sha256 != (snapshot?.Fingerprint() ?? SourceSha256) || proof.Source.Revision != snapshot?.Revision ||
            (proof.ExternalWeights is { Length: > 0 }) != RequiresCheckpoint ||
            (training.Frozen != null) != RequiresCheckpoint || proof.Graph is not { Opset: 18, IrVersion: <= 11 } ||
            proof.RequestSha256 != RequestSha256)
            throw Invalid();
        var parameters = training.Parameters.Select(p => p.Parameter).ToArray();
        var objective = _request.Training?.Objective is { } goal
            ? new TrainingObjective(goal.Kind!, goal.Output!, goal.Target, parameters)
            : new TrainingObjective("loss", Loss!, null, parameters);
        if (RequiresCheckpoint) TrainingGoal.Verify(proof, objective);
        var publicOutputs = proof.Outputs.Where(p => p.Role == "output" || p.Role == "loss" && objective.Kind == "loss");
        if (!publicOutputs.Select(p => p.Name).SequenceEqual(Outputs) ||
            objective.Kind == "loss" && proof.Outputs.SingleOrDefault(p => p.Role == "loss")?.Name != Loss)
            throw Invalid();

        VerifyInputs(proof.Inputs.Where(p => p.Role == "input" && p.Name != objective.Target).ToArray());
        VerifyBounds(proof.Dimensions, proof.Relations);
        if (parameters.Distinct(StringComparer.Ordinal).Count() != parameters.Length ||
            Parameters != null && !parameters.ToHashSet(StringComparer.Ordinal).SetEquals(Parameters))
            throw new InvalidDataException("The selected parameters differ from the approved training request.");
        var inputs = proof.Outputs.Where(p => p.Role == "gradient" && p.Input != null).Select(p => p.Input!);
        if (!inputs.ToHashSet(StringComparer.Ordinal).SetEquals(DifferentiatedInputs))
            throw new InvalidDataException("Unexpected differentiated inputs.");
        return objective;
    }
}
