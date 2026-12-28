using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services;

public sealed partial class BackgroundWorkService
{
    internal sealed record CapturedHubGraph(HubGraph Graph, IReadOnlyDictionary<string, long[]>? Tokens = null,
        ProcessedText? Processor = null, PreparedMedia? Media = null);

    internal static Task<CapturedHubGraph> CaptureGraphAsync(HubClient hub, GraphImport request, string path,
        long maxGraphBytes, long maxExternalBytes, string account, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return CaptureOnWindowsAsync(hub, request, path, maxGraphBytes, maxExternalBytes, account, ct);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<CapturedHubGraph> CaptureOnWindowsAsync(HubClient hub, GraphImport request, string path,
        long maxGraphBytes, long maxExternalBytes, string account, CancellationToken ct)
    {
        if (request.File != null || string.IsNullOrEmpty(request.Revision) || maxExternalBytes <= 0 ||
            request.AdapterLayout != null && request.BaseModel == null)
            throw new NotSupportedException("A capture requires a pinned public checkpoint and external storage.");
        long limit = Math.Min(maxGraphBytes, OnnxPackageDto.MaxGraphBytes);
        var cache = CaptureCache.Shared;
        long generation = cache.Generation;
        if (request.ApprovedProgram != null)
        {
            var local = request.ApprovedProgram;
            var state = await hub.SnapshotForModuleAsync(request.Repository, request.Revision, request.ProgramFile!,
                local.SourceBytes, maxExternalBytes, ct).ConfigureAwait(false);
            var approved = local.WithExternalState(state);
            string localKey = CaptureCache.Key(state, account, AppContainerWorker.CaptureDigest,
                "linked-module.v1"u8, Encoding.ASCII.GetBytes(approved.Identity()));
            var result = await cache.GetOrCreateAsync(localKey, generation, limit,
                () => ExportModuleAsync(approved, state, limit, ct), ct).ConfigureAwait(false);
            await File.WriteAllBytesAsync(path, result.Graph, ct).ConfigureAwait(false);
            return new(state.BindGraph(result.Graph));
        }
        var call = LibraryCall.Parse(request.Call);
        request.Processor?.Validate();
        bool generateText = request.Processor?.Generation != null || request.MediaGeneration != null;
        if (request.MediaGeneration != null && (request.SelectedMedia == null || request.Processor != null ||
            !request.MediaGeneration.IsValid()))
            throw new InvalidDataException("Choose a media input and a valid token limit.");
        if (generateText && (request.LibraryTask != null || request.ClassName != null))
            throw new InvalidDataException("A text generator resolves its own task and decoder class.");
        var media = request.SelectedMedia;
        InputProcessor? kind = (media, request.Processor) switch
        {
            (not null, not null) => InputProcessor.TextAndMedia,
            (not null, null) when generateText => InputProcessor.TextAndMedia,
            (not null, null) => InputProcessor.Media,
            (null, not null) => InputProcessor.Text,
            _ => null
        };
        var snapshot = await (request switch
        {
            { Generation: not null } => hub.SnapshotPipelineAsync(request.Repository, request.Revision, maxExternalBytes, ct),
            { BaseModel: not null } => hub.SnapshotWithAdapterAsync(request.Repository, request.Revision, request.BaseModel,
                request.AdapterScale, maxExternalBytes, ct, layout: request.AdapterLayout, processorKind: kind, includeGeneration: generateText),
            _ => hub.SnapshotAsync(request.Repository, request.Revision, maxExternalBytes, ct, includeLibraryIndex: true,
                processorKind: kind, includeGeneration: generateText)
        }).ConfigureAwait(false);
        if (call?.UsesCache == true && (snapshot.Library != "transformers" || snapshot.Adapters.Count > 0 ||
            request.LibraryTask is not (null or "auto" or "text-generation")))
            throw new InvalidDataException("The stateful decoder needs a Transformers text-generation model.");
        var source = LibrarySource.Describe(snapshot, request.Generation?.Task ?? request.LibraryTask ??
            (snapshot.Component != null || generateText || call?.UsesCache == true || kind == InputProcessor.TextAndMedia ? "auto" : null),
            request.ClassName, request.Operation, media?.Describe(request.Processor, request.MediaGeneration) ?? request.Processor);
        byte[] options = LibrarySource.Request(source, call, constants: request.Generation?.Options());
        string key = CaptureCache.Key(snapshot, account, AppContainerWorker.CaptureDigest, options,
            media == null ? default : media.Source);
        var export = await cache.GetOrCreateAsync(key, generation, limit, async () =>
        {
            var program = await CaptureWorker.RunAsync(folder =>
            {
                LibrarySource.Write(folder, snapshot, options, ct);
                media?.Write(folder, ct);
            }, limit, ct, media: media != null).ConfigureAwait(false);
            IReadOnlyDictionary<string, long[]>? tokens = null;
            ProcessedText? processed = null;
            PreparedMedia? tensors = null;
            byte[] graph = await Task.Run(() =>
                OnnxCapture.Bind(snapshot, program.Graph, program.Manifest, limit, ct,
                    (manifest, _) =>
                    {
                        manifest.VerifyRequest(options);
                        manifest.RequireExportGuards();
                        if (request.ClassName != null && request.ClassName != manifest.Source.ClassName ||
                            request.LibraryTask != null && request.LibraryTask != manifest.Source.Task)
                            throw new InvalidDataException("A different model implementation was returned.");
                        call?.Verify(manifest);
                        if (call == null && manifest.Relations != null)
                            throw new InvalidDataException("Unexpected dimension relation.");
                        if (media != null)
                        {
                            media.VerifyEncoder(manifest);
                            tensors = LibraryMedia.Inputs(snapshot, manifest, program.Processor, program.PrivateTensors,
                                ct, request.Processor?.MaxLength, request.MediaGeneration);
                        }
                        else if (request.Processor is { } processor)
                            (tokens, processed) = processor.Inputs(snapshot, manifest, program.Processor);
                        else if (program.Processor != null || manifest.Capture?.Processor != null)
                            throw new InvalidDataException("Unexpected processor output.");
                        else
                            tokens = request.Generation?.Inputs(snapshot, manifest);
                    }), ct).ConfigureAwait(false);
            return new ValidatedExport(graph, tokens, processed, tensors);
        }, ct).ConfigureAwait(false);
        await File.WriteAllBytesAsync(path, export.Graph, ct).ConfigureAwait(false);
        return new(snapshot.BindGraph(export.Graph), export.Tokens, export.Processor, export.Media);
    }

    [SupportedOSPlatform("windows")]
    private static async Task<ValidatedExport> ExportModuleAsync(LocalModuleBundle approved, CheckpointSnapshot state,
        long limit, CancellationToken ct)
    {
        var consent = new LocalModuleApproval(Convert.FromHexString(approved.SourceSha256));
        byte[] data = await CaptureWorker.ExportModuleAsync(folder =>
        {
            approved.Stage(folder, ct);
            SnapshotShard.WriteHeaders(folder, state.Shards, ct);
        }, consent, async (folder, token) =>
        {
            var graph = await CaptureFiles.ReadAsync(Path.Combine(folder, "model.onnx"), limit, token).ConfigureAwait(false);
            var manifest = await CaptureFiles.ReadAsync(Path.Combine(folder, "manifest.json"), 32 << 20, token)
                .ConfigureAwait(false);
            return LocalModuleGraph.Bind(approved, state, graph, manifest, limit, token);
        }, ct).ConfigureAwait(false);
        return new(data);
    }
}
