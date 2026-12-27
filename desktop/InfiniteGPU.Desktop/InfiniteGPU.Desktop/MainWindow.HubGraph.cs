using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Compute.Hub;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Desktop;

public sealed partial class MainWindow
{
    private readonly object _graphSync = new();
    private CancellationTokenSource? _graphImport;
    private Guid _importTask;

    private Task CancelImportAsync(JsonNode? payload)
    {
        if (Guid.TryParse(payload?["taskId"]?.GetValue<string>(), out var id)) CancelGraphImport(id);
        return Task.CompletedTask;
    }

    private void CancelGraphImport(Guid? id = null)
    {
        lock (_graphSync)
            if (id == null || _importTask == id) _graphImport?.Cancel();
    }

    private async Task<JsonNode?> HandlePrepareTrainingAsync(JsonNode? payload, IReadOnlyList<object> additionalObjects)
    {
        var request = payload.Deserialize<TrainingImport>(JsonSerializerOptions.Web) ?? throw new ArgumentException();
        string path = SelectedModel(additionalObjects);
        try
        {
            return await RunImportAsync(request.TaskId, ct => Task.Run(() =>
                _backgroundWorkService.PrepareTrainingAsync(path, request, ct), ct));
        }
        catch (Exception error) when (error is NotSupportedException or IOException or InvalidDataException or InvalidOperationException
            or TimeoutException or JsonException or ArgumentException)
        {
            return new JsonObject
            {
                ["error"] = error is TimeoutException
                    ? "Training preparation timed out. Try a smaller model or use prepared training files."
                    : "Could not prepare this model for SGD. Check the FP32 parameters and loss, or use prepared training files."
            };
        }
    }

    private async Task<JsonNode?> PrepareHubTrainingAsync(JsonNode? payload)
    {
        var request = payload.Deserialize<TrainingImport>(JsonSerializerOptions.Web) ?? throw new ArgumentException();
        if (request.Hub == null) throw new ArgumentException();
        try
        {
            return await RunImportAsync(request.TaskId, ct => Task.Run(() =>
                _backgroundWorkService.PrepareTrainingAsync(null, request, ct), ct));
        }
        catch (CaptureSelectionException selection) { return LibraryChoices(selection); }
        catch (CaptureIssue issue) { return LibraryIssue(issue, request.Objective?.Parameters?.Length ?? 0); }
        catch (Exception error) when (error is NotSupportedException or IOException or InvalidDataException or InvalidOperationException
            or TimeoutException or JsonException or ArgumentException or System.Net.Http.HttpRequestException)
        {
            return new JsonObject
            {
                ["error"] = error is TimeoutException
                    ? "Training preparation timed out. Try a smaller model or use prepared training files."
                    : "Check the public checkpoint, training goal and parameters to update."
            };
        }
    }

    private async Task<JsonNode?> RunImportAsync<T>(Guid id, Func<CancellationToken, Task<T>> run)
    {
        using var source = new CancellationTokenSource();
        lock (_graphSync)
        {
            if (_isShuttingDown || _graphImport != null) throw new InvalidOperationException();
            _graphImport = source;
            _importTask = id;
        }
        try
        {
            var graph = await run(source.Token);
            return JsonSerializer.SerializeToNode(graph, JsonSerializerOptions.Web);
        }
        finally
        {
            lock (_graphSync) _graphImport = null;
        }
    }

    private sealed record DecodeTextRequest(Guid TaskId, PinnedTokenDecoder Source, int[] TokenIds);

    private async Task<JsonNode?> DecodeTextAsync(JsonNode? payload)
    {
        try
        {
            var request = payload.Deserialize<DecodeTextRequest>(JsonSerializerOptions.Web);
            if (request is not { Source.Decoder: { } decoder, TokenIds.Length: > 0 and <= 128 } ||
                request.TaskId == Guid.Empty || !decoder.IsValid() || request.TokenIds.Length > decoder.MaxNewTokens ||
                Array.Exists(request.TokenIds, id => (uint)id >= (uint)decoder.VocabSize))
                throw new InvalidDataException("Invalid decoder request.");
            return await RunImportAsync(request.TaskId, async ct =>
            {
                using var hub = new HubClient();
                var tokenizer = await hub.GetTextDecoderAsync(request.Source, ct).ConfigureAwait(false);
                var text = await CaptureWorker.DecodeAsync(dir => tokenizer.Write(dir, request.TokenIds, ct), ct)
                    .ConfigureAwait(false);
                return new { text };
            });
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException or
            InvalidDataException or TimeoutException or InvalidOperationException or JsonException or
            System.Net.Http.HttpRequestException)
        {
            return new JsonObject { ["error"] = "Could not read the generated text on this PC. The token IDs are still available." };
        }
    }

    private Task<JsonNode?> ImportGraphAsync(JsonNode? payload) => ImportGraphCoreAsync(payload, null);

    private Task<JsonNode?> ImportMediaGraphAsync(JsonNode? payload, IReadOnlyList<object> additionalObjects) =>
        ImportGraphCoreAsync(payload, SelectedModel(additionalObjects));

    private async Task<JsonNode?> ImportGraphCoreAsync(JsonNode? payload, string? mediaPath)
    {
        var request = payload.Deserialize<GraphImport>(JsonSerializerOptions.Web) ?? throw new ArgumentException();
        try
        {
            return await RunImportAsync(request.TaskId, async ct =>
            {
                if (mediaPath != null)
                {
                    if (!request.Capture || request.Processor?.TextPair != null || request.Processor?.Generation != null ||
                        request.Generation != null || request.MediaGeneration != null &&
                            (request.Processor != null || !request.MediaGeneration.IsValid()) ||
                        request.ProgramFile != null || request.Operation != null || request.File != null ||
                        !HubLocation.Valid(request.Repository) || !HubRevision.ValidCommit(request.Revision))
                        throw new InvalidDataException("A verified public model and media file are required.");
                    string extension = Path.GetExtension(mediaPath).ToLowerInvariant();
                    string kind = extension switch
                    {
                        ".jpeg" or ".jpg" or ".png" or ".webp" or ".bmp" => "image",
                        ".wav" => "audio",
                        _ => throw new InvalidDataException("Select an image or a PCM WAV file.")
                    };
                    var data = await Task.Run(() => CaptureFiles.ReadAsync(mediaPath, LibraryMedia.MaxInput, ct), ct);
                    request = request with { SelectedMedia = new LibraryMedia(kind, data) };
                }
                if (request.ProgramFile != null)
                {
                    if (!request.Capture || request.File != null || request.BaseModel != null ||
                        !HubLocation.Valid(request.Repository) || !HubRevision.ValidCommit(request.Revision) ||
                        !HubClient.IsProgramFile(request.ProgramFile) || !DispatcherQueue.HasThreadAccess ||
                        Interlocked.Exchange(ref _consentOpen, 1) != 0)
                        throw new InvalidDataException("A verified public checkpoint and local program are required.");
                    try
                    {
                        string binding = $"{request.Repository}@{request.Revision}/{request.ProgramFile}";
                        var module = await PickModuleAsync(false, binding, ct) ?? throw new OperationCanceledException();
                        request = request with { ApprovedProgram = module };
                    }
                    finally { Interlocked.Exchange(ref _consentOpen, 0); }
                }
                return await _backgroundWorkService.ImportGraphAsync(request, ct);
            });
        }
        catch (OperationCanceledException) when (request.ProgramFile != null)
        {
            return new JsonObject { ["error"] = "The model import was canceled." };
        }
        catch (CaptureSelectionException selection)
        {
            return LibraryChoices(selection);
        }
        catch (CaptureIssue issue) when (request.ProgramFile == null) { return LibraryIssue(issue); }
        catch (SamplingRateException) when (mediaPath != null)
        {
            return new JsonObject { ["error"] = "Choose a WAV file with the sample rate required by this model." };
        }
        catch (Exception error) when (mediaPath != null && error is NotSupportedException or IOException or
            InvalidDataException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            return new JsonObject { ["error"] = request.MediaGeneration != null
                ? "This model could not generate text from the file. Check the file type and token limit, or turn off text generation for raw outputs."
                : "This PC could not prepare the file with the selected model. Choose a compatible image or WAV file, or supply tensors directly." };
        }
        catch (Exception error) when (request.Capture && error is NotSupportedException or InvalidDataException
            or InvalidOperationException or TimeoutException or System.Text.Json.JsonException)
        {
            return new JsonObject
            {
                ["error"] = error is TimeoutException
                    ? "The import took too long. Try a local ONNX export."
                    : request.Processor?.Generation != null
                    ? "This model could not generate text on this PC. Check the token limits or turn off text generation for raw outputs."
                    : request.Processor != null
                    ? "The model could not prepare these text inputs. Check the token limit or clear the text to provide tensors directly."
                    : "This model could not be converted on this PC. Choose another checkpoint or a local ONNX export."
            };
        }
        catch (NotSupportedException)
        {
            return new JsonObject { ["error"] = "Choose a public model with an eligible license and a self-contained ONNX export. Check the file path." };
        }
        catch (InvalidDataException)
        {
            return new JsonObject { ["error"] = "Check that the ONNX export is complete and within the model size limit." };
        }
    }

    private static JsonObject LibraryIssue(CaptureIssue issue, int parameters = 0) => new()
    {
        ["error"] = issue.Message,
        ["diagnostic"] = JsonSerializer.SerializeToNode(issue.ForParameterCount(parameters), CaptureDiagnostic.Protocol)
    };

    private static JsonObject LibraryChoices(CaptureSelectionException selection) => new()
    {
        ["error"] = selection.Choices.Count == 1
            ? "The original implementation is unavailable. Review this compatible class before continuing."
            : "Choose what the installed model library should prepare.",
        ["choices"] = JsonSerializer.SerializeToNode(selection.Choices, JsonSerializerOptions.Web)
    };
}
