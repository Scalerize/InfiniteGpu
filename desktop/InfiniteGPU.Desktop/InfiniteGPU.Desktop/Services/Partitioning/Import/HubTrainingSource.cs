using System;
using System.IO;
using System.Linq;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

/// <summary>A versioned library supplies the model implementation. The Hub supplies data only.</summary>
internal sealed record HubTrainingSource(string Model, string? Revision, string? LibraryTask, string? ClassName,
    string? Frozen = null, string? BaseModel = null, double AdapterScale = 1, string? Call = null)
{
    internal byte[] Request(TrainingObjective objective, CheckpointSnapshot? snapshot = null)
    {
        if (!HubLocation.Valid(Model) || !HubRevision.ValidCommit(Revision) ||
            (LibraryTask == null) != (ClassName == null) || LibraryTask?.Length > 96 || ClassName?.Length > 96 ||
            Frozen is not (null or "adapter" or "automatic" or "explicit") ||
            (Frozen == "adapter") != (BaseModel != null) || BaseModel is { Length: 0 or > 1024 } ||
            (Frozen == "adapter" ? !double.IsFinite(AdapterScale) || AdapterScale == 0 || Math.Abs(AdapterScale) > 3.4e38 :
                AdapterScale != 1) ||
            Frozen == "explicit" && (objective.Parameters is not { Length: > 0 and <= 1023 } ||
                objective.Parameters.Any(p => string.IsNullOrWhiteSpace(p) || p.Length > 1024) ||
                objective.Parameters.Distinct(StringComparer.Ordinal).Count() != objective.Parameters.Length))
            throw new InvalidDataException("Choose a public model and a supervised training task.");
        var call = LibraryCall.Parse(Call);
        if (call == null)
        {
            if (objective is not { Kind: "mse" or "crossEntropy", Output: "logits", Target: "labels" })
                throw new InvalidDataException("Choose a training goal or supply a model signature.");
        }
        else
        {
            if (Frozen is not ("explicit" or "adapter")) throw new InvalidDataException("Choose the parameters to train.");
            call.CheckGoal(objective);
        }
        var task = LibraryTask ?? "auto";
        object source = snapshot != null ? LibrarySource.Describe(snapshot, task, ClassName) :
            new { kind = "transformers", path = "snapshot", revision = Revision, task, className = ClassName };
        return LibrarySource.Request(source, call, new
        {
            artifacts = "sgd", loss = objective.Kind == "loss" ? objective.Output : null,
            objective = objective.Kind == "loss" ? null : new { objective.Kind, objective.Output, objective.Target },
            frozen = Frozen == null ? null : new { version = 1, selection = Frozen },
            parameters = Frozen == "explicit" ? objective.Parameters : null
        });
    }

    internal TrainingObjective Validate(CaptureManifest proof, TrainingObjective requested)
    {
        var frozen = proof.TrainingArtifacts?.Frozen;
        string? revision = Frozen == "adapter" ? BaseModel?.Split('@').LastOrDefault() : Revision;
        if (proof.Source.Kind != "transformers" && !(proof.Source.Kind == "diffusers" && Call != null && Frozen == "explicit") ||
            proof.Source.Revision != revision ||
            ClassName != null && proof.Source.ClassName != ClassName ||
            LibraryTask != null && proof.Source.Task != LibraryTask ||
            proof.TrainingArtifacts is not { } bundle || frozen?.Selection != Frozen)
            throw Invalid();
        var call = LibraryCall.Parse(Call);
        call?.CheckGoal(requested);
        call?.Verify(proof, requested);
        TrainingGoal.Verify(proof, requested);
        var parameters = bundle.Parameters.Select(p => p.Parameter).ToArray();
        if (Frozen is null or "automatic")
        {
            if (proof.Capture?.Head is not { Selection: "automatic", Width: > 0, Parameters.Length: > 0 and <= 4096 } head ||
                head.Parameters.Length != parameters.Length || !head.Parameters.ToHashSet(StringComparer.Ordinal).SetEquals(parameters))
                throw Invalid();
            parameters = head.Parameters;
        }
        if (requested.Parameters == null || requested.Parameters.Length > 0 &&
            !requested.Parameters.ToHashSet(StringComparer.Ordinal).SetEquals(parameters)) throw Invalid();
        return Frozen == "explicit" ? requested : requested with { Parameters = parameters };

        static InvalidDataException Invalid() => new("The selected model and the training parameters do not match.");
    }
}
