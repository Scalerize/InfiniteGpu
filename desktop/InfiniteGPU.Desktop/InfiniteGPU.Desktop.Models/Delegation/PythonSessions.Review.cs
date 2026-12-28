using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;

namespace InfiniteGPU.Desktop.Services.Delegation;

internal sealed partial class PythonSessions
{
    private static RunTarget Destination(string target) => target switch
    {
        "network" => RunTarget.Network, "mixed" => RunTarget.Mixed, "personal" => RunTarget.Personal,
        _ => throw new InvalidDataException()
    };

    internal async Task<JsonNode?> PrepareTrainingAsync(JsonNode delegation, Guid taskId, bool personal,
        LocalModuleBundle approved, long generation, CancellationToken ct)
    {
        if (_host.Closing || !_host.HasAccess || _identity == null || generation != AccountGeneration)
            throw new OperationCanceledException(ct);
        var live = delegation.Deserialize<PythonRequest>(PythonJson);
        if (!Available || live is not { Version: 1, Mode: "training" } || live.TaskId == Guid.Empty ||
            live.TaskId != taskId || personal != (live.Target == "personal")) throw new InvalidDataException();
        var target = Destination(live.Target);
        var bundle = await Task.Run(() => approved.ForDelegatedTrainingAsync(ct), ct);
        ct.ThrowIfCancellationRequested();
        if (generation != AccountGeneration) throw new OperationCanceledException(ct);
        return RegisterPythonSelection(live, target, bundle);
    }

    private async Task<JsonNode?> PreparePythonAsync(PythonRequest request)
    {
        if (!Available || request.Mode != "inference") return Status("unsupported");
        if (request.Version != 1 || request.TaskId == Guid.Empty || request.Name is not { Length: > 0 and <= 128 } ||
            string.IsNullOrWhiteSpace(request.Name) || request.Name.Any(char.IsControl) ||
            _history.Any(item => item.Request.TaskId == request.TaskId)) return Status("invalid");
        var target = Destination(request.Target);
        if (_active != null || _draft != null || _selection != null) return Status("busy");
        if (_history.Count(item => item.Result != null) >= PythonResultSlots) return Status("storage");
        return await PythonDialogAsync(request.TaskId, async ct =>
        {
            var bundle = await _host.PickAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (bundle == null) return Status("canceled");
            if (bundle.Gradients) return Status("unsupported");
            return RegisterPythonSelection(request, target, bundle);
        });
    }

    private JsonNode? RegisterPythonSelection(PythonRequest request, RunTarget target, LocalModuleBundle bundle)
    {
        if (_host.Closing || _identity == null || _identityChange.CurrentCount == 0)
            return Status("denied");
        if (_active != null || _draft != null || _selection != null) return Status("busy");
        if (_history.Count(item => item.Result != null) >= PythonResultSlots) return Status("storage");
        if ((request.Mode == "training") != bundle.Gradients || request.Name is not { Length: > 0 and <= 128 } ||
            string.IsNullOrWhiteSpace(request.Name) || request.Name.Any(char.IsControl) ||
            _history.Any(item => item.Request.TaskId == request.TaskId)) return Status("invalid");
        var selection = new PythonSelection(request, target, bundle, Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(30));
        _selection = selection;
        _ = ExpirePythonSelectionAsync(selection.Id, selection.Expires);
        return JsonSerializer.SerializeToNode(new
        {
            Status = "ready",
            Model = new
            {
                request.Version, request.TaskId, request.Target, request.Mode, ModelId = selection.Id,
                ExpiresAtUtc = selection.Expires, bundle.Review.Inputs, bundle.Review.Outputs, bundle.Review.FileCount
            }
        }, JsonSerializerOptions.Web);
    }

    private async Task ExpirePythonSelectionAsync(Guid id, DateTimeOffset expires)
    {
        var delay = expires - DateTimeOffset.UtcNow;
        try { if (delay > TimeSpan.Zero) await Task.Delay(delay, _host.Lifetime); }
        catch (OperationCanceledException) { return; }
        if (_selection?.Id == id) _selection = null;
    }

    private async Task<JsonNode?> QuotePythonAsync(PythonInputs values, IReadOnlyList<object> files)
    {
        if (values.Version != 1 || values.Inputs is not { Length: <= 128 } || files.Count > 128)
            return Status("invalid");
        if (_selection is not { } selection || selection.Id != values.ModelId ||
            selection.Request.TaskId != values.TaskId || selection.Expires <= DateTimeOffset.UtcNow)
            return Status("expired");
        if (selection.Model.Gradients != (values.Training != null) ||
            values.Training is { } training && (training.Epochs is < 1 or > 64 ||
                !(training.LearningRate is >= 1e-10f and <= 1f))) return Status("invalid");
        var request = selection.Request;
        var target = selection.Target;
        var ports = selection.Model.Review.Inputs;
        if (ports.Length != values.Inputs.Length || values.Inputs.Any(v => v == null) ||
            files.Count != values.Inputs.Count(v => v.Json == null)) return Status("invalid");
        return await PythonDialogAsync(request.TaskId, async ct =>
        {
            _draft = null;
            var paths = _host.ResolveInputs(files);
            var bundle = await Task.Run(async () =>
            {
                var inputs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                int remaining = 128 << 20;
                int nextFile = 0;
                for (int i = 0; i < ports.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var value = values.Inputs[i];
                    if (value.Name != ports[i].Name || remaining <= 0) throw new InvalidDataException();
                    byte[] data = value.Json is { } json
                        ? ModuleInputCodec.EncodeJson(ports[i], json, remaining, ct)
                        : await _host.ReadAsync(paths[nextFile++], remaining, ct).ConfigureAwait(false);
                    remaining -= data.Length;
                    inputs.Add(value.Name, data);
                }
                return await selection.Model.WithInputsAsync(inputs, ct).ConfigureAwait(false);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (_selection != selection) return Status("expired");
            var review = bundle.Review;
            // A fresh nonce prevents a stable fingerprint of the user's files reaching the API.
            var scope = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { Nonce = Guid.NewGuid(), request.TaskId, request.Mode, target, values.Training, bundle.Files })));
            var limits = new RegionQuoteRequest(null, 2L << 30, 360, scope)
            {
                TrainingPhases = values.Training != null
            };
            var offer = await _host.CreateApi().QuoteAsync(target, limits, ct);
            ct.ThrowIfCancellationRequested();
            if (_selection != selection) return Status("expired");
            var quote = offer.Quote;
            if (values.Training is { } config &&
                (config.Epochs > quote.MaxCalls / 2 || config.Epochs > quote.MaxOperations / 2))
                return Status("invalid");
            var draft = new PythonDraft(request, bundle, offer, Guid.NewGuid(), values.Training);
            _draft = draft;
            _ = ExpirePythonDraftAsync(draft.LocalId, quote.ExpiresAtUtc);
            return JsonSerializer.SerializeToNode(new
            {
                Status = "ready",
                Quote = new
                {
                    request.Version, request.TaskId, request.Target, request.Mode, QuoteId = draft.LocalId,
                    quote.ExpiresAtUtc, quote.UnitPriceUsd, MaxChargeUsd = quote.MaximumUsd,
                    MaxDurationSeconds = limits.DurationSeconds, limits.MaxTransferBytes, quote.MaxCalls,
                    quote.MaxOperations,
                    review.Inputs, review.Outputs, review.FileCount, values.Training
                }
            }, JsonSerializerOptions.Web);
        });
    }

    private async Task ExpirePythonDraftAsync(Guid localId, DateTimeOffset expires)
    {
        var delay = expires - DateTimeOffset.UtcNow;
        if (delay > TimeSpan.Zero)
        {
            try { await Task.Delay(delay < TimeSpan.FromMinutes(10) ? delay : TimeSpan.FromMinutes(10), _host.Lifetime); }
            catch (OperationCanceledException) { return; }
        }
        if (_draft?.LocalId == localId) _draft = null;
    }
}
