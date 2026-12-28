using System;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

/// <summary>A verified, user-scoped training program. Capture and validation do not grant upload access.</summary>
internal sealed record TrainingDraft(string Key, OnnxSignature Signature, CapturedFiles Files, long Created,
    byte[] Program, byte[] Manifest, CapturedSgdDto Plan, TrainingObjective Objective)
{
    internal static string CacheKey(TrainingMaterial source, Guid task, string identity, string runtime)
    {
        string? model = source.Hub == null ? null : FormattableString.Invariant(
            $"{source.Hub.Model}\n{source.Hub.BaseModel}\n{source.Hub.AdapterScale:R}");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(task.ToByteArray());
        hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        hash.AppendData(Encoding.ASCII.GetBytes(source.Digest));
        hash.AppendData(Encoding.ASCII.GetBytes(runtime));
        if (model != null) hash.AppendData(SHA256.HashData(Encoding.UTF8.GetBytes(model)));
        hash.AppendData(source.Options);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    [SupportedOSPlatform("windows")]
    internal static async Task<TrainingDraft> CreateAsync(string key, TrainingMaterial source, TrainingImport request,
        HubClient? remote, long limit, CancellationToken ct)
    {
        await source.MaterializeAsync(remote, limit, ct).ConfigureAwait(false);
        CapturedProgram program;
        OnnxPackageDto? package = null;
        if (source.Frozen != null)
            (program, package) = await source.Frozen.CaptureAsync(remote!, limit, ct).ConfigureAwait(false);
        else
        {
            var derivative = await DeriveAsync(source, request.Objective, limit, ct).ConfigureAwait(false);
            program = OnnxTrainingCapture.Assemble(derivative, limit, ct);
        }
        var files = program.Files ?? throw new InvalidDataException("Incomplete training capture.");
        var (signature, manifest) = OnnxTrainingCapture.Verify(program.Graph, program.Manifest, files.Training, files.Optimizer,
            files.Checkpoint, source.Frozen?.Snapshot.Fingerprint() ?? source.Module?.SourceSha256 ?? source.Digest,
            source.Hub == null && source.Module == null ? request.Objective : null, ct, package);
        manifest.RequireExportGuards();
        if (source.Hub != null) manifest.VerifyRequest(source.Frozen?.Request ?? source.Options);
        var objective = source.Module?.TrainingObjective(manifest, source.Frozen?.Snapshot) ??
            source.Hub?.Validate(manifest, request.Objective) ?? request.Objective;
        var bundle = manifest.TrainingArtifacts!;
        var plan = new CapturedSgdDto("", Convert.ToHexStringLower(SHA256.HashData(program.Manifest)),
            "", manifest.Graph.Sha256, "", false)
        {
            Loss = manifest.Outputs.Single(p => p.Role == "loss").Name,
            Gradients = bundle.Parameters.Select(p => p.Gradient).ToArray(),
            GraphSha256 = bundle.GraphSha256,
            CheckpointSha256 = bundle.Checkpoint.Sha256,
            CheckpointBytes = bundle.Checkpoint.Bytes, Weights = package
        };
        return new(key, signature, files, TimeProvider.System.GetTimestamp(), program.Graph, program.Manifest, plan, objective);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<CapturedProgram> DeriveAsync(TrainingMaterial source, TrainingObjective objective,
        long limit, CancellationToken ct)
    {
        if (source.OnnxGraph is { } graph)
        {
            try
            {
                var joint = objective.Derive(graph, source.Options, limit, ct);
                return new(joint.Graph, joint.Manifest);
            }
            catch (ArchitectureDerivativeRequiredException)
            {
                // Leave unsupported reverse rules to the isolated architecture exporter.
            }
        }
        return await CaptureWorker.RunAsync(folder => source.Write(folder, ct), limit, ct,
            approval: source.Approval).ConfigureAwait(false);
    }

    internal void CheckLimits(TrainingImport request, TrainingMaterial source, long limit)
    {
        if (Plan.Weights is { } pinned && (request.SubtaskId != null && !request.Partition ||
                pinned.WeightBytes > request.ExternalBytes - pinned.GraphBytes ||
                source.Hub?.Frozen == null && source.Checkpoint == null) ||
            Files.Training.Length > limit || Files.Optimizer.Length > limit || Files.Checkpoint.Length > limit ||
            request.Partition && (Program.Length > limit || Manifest.Length > limit || Plan.Gradients.Length > 1023))
            throw new InvalidDataException("Training files exceed this account's size limit.");
    }
}
