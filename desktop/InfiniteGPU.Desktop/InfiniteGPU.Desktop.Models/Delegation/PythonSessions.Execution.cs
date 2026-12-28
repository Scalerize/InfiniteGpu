using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.PyTorch;

namespace InfiniteGPU.Desktop.Services.Delegation;

internal sealed partial class PythonSessions
{
    private async Task<JsonNode?> StartPythonAsync(PythonConfirmation request)
    {
        if (request.Version != 1 || !request.Confirmed || request.TaskId == Guid.Empty || request.QuoteId == Guid.Empty)
            return Status("denied");
        if (_draft is not { } draft || draft.LocalId != request.QuoteId || draft.Request.TaskId != request.TaskId)
            return Status("expired");
        return await PythonDialogAsync(request.TaskId, async ct =>
        {
            _draft = null; // A confirmation can only be used once, including after a refusal.
            _selection = null;
            if (!Available) return Status("unsupported");
            var offer = draft.Offer;
            var quote = offer.Quote;
            var now = DateTimeOffset.UtcNow;
            if (quote.ExpiresAtUtc <= now) return Status("expired");
            using var confirm = CancellationTokenSource.CreateLinkedTokenSource(ct);
            confirm.CancelAfter(quote.ExpiresAtUtc - now);
            if (!await _host.ConfirmAsync(quote, confirm.Token)) return Status("canceled");
            ct.ThrowIfCancellationRequested();
            var remaining = quote.ExpiresAtUtc - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) return Status("expired");

            var run = new PythonRun(draft.Request, quote.MaximumUsd);
            void Progress(RegionProgress value) => _host.Enqueue(() =>
            {
                if (!_history.Contains(run)) return;
                run.Progress = value;
                if (run.State == "waiting") run.State = "running";
                NotifyPythonProgress();
            });
            RemoteRegionSession session;
            try
            {
                run.Stop.CancelAfter(remaining);
                session = offer.Accept(offer.Limits.ScopeSha256, quote.Target,
                    decimal.Parse(quote.MaximumUsd, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture),
                    quote.MaxOperations, Progress, run.Stop.Token);
            }
            catch
            {
                run.Stop.Dispose();
                throw;
            }

            if (_history.Count >= 100)
                _history.RemoveAt(_history.FindLastIndex(item => item.Result == null));
            _history.Insert(0, run);
            _active = run;
            _work = ExecutePythonAsync(run, draft.Bundle, session, draft.Training);
            return Status("accepted");
        });
    }

    private async Task ExecutePythonAsync(PythonRun run, LocalModuleBundle bundle, RemoteRegionSession session,
        PythonSgd? training)
    {
        try
        {
            await using (session)
            {
                var executor = new FxRegionExecutor(session, session.Policy, FxBinding.DesktopRegionBytes, training != null);
                var result = training == null
                    ? await DelegatedModule.RunAsync(bundle, executor, session.MaxCalls, run.Stop.Token)
                    : await DelegatedModule.TrainAsync(bundle, executor, session.MaxCalls, training.Epochs,
                        training.LearningRate, run.Stop.Token);
                run.Stop.Token.ThrowIfCancellationRequested();
                run.Result = result;
            }
            run.State = "completed";
        }
        catch (Exception ex)
        {
            run.State = run.State == "canceling" ? "canceled" : "failed";
            Debug.WriteLine($"Delegation ended with {ex.GetType().Name}.");
        }
        finally
        {
            _active = null;
            run.Stop.Dispose();
            NotifyPythonProgress();
        }
    }

    private Task<JsonNode?> ListPythonAsync(PythonList request)
    {
        if (request.Version != 1) return Task.FromResult(Status("invalid"));
        IEnumerable<PythonRun> history = _identity != null && _identityChange.CurrentCount > 0
            ? _history : [];
        var rows = history.Select(run => new
        {
            run.Request.TaskId, run.Request.Name, run.Request.Mode, run.Request.Target,
            run.State, DelegatedOperations = run.Progress.Operations, MaxChargeUsd = run.Maximum,
            EstimatedUsd = run.Progress.EstimatedCost.ToString("0.############", CultureInfo.InvariantCulture),
            CanSaveResults = run != _active && run.Result != null
        });
        return Task.FromResult(JsonSerializer.SerializeToNode(new { Version = 1, Sessions = rows }, JsonSerializerOptions.Web));
    }

    private async Task<JsonNode?> CancelPythonAsync(PythonCommand request)
    {
        if (request.Version != 1 || request.TaskId == Guid.Empty) return Status("invalid");
        if (_draft?.Request.TaskId == request.TaskId) _draft = null;
        if (_selection?.Request.TaskId == request.TaskId) _selection = null;
        if (_dialog is { } dialog && dialog.TaskId == request.TaskId) dialog.Stop.Cancel();
        if (_active is not { } run || run.Request.TaskId != request.TaskId)
            return Status("canceled");
        run.State = "canceling";
        await run.Stop.CancelAsync();
        return Status("canceling");
    }

    private async Task<JsonNode?> SavePythonAsync(PythonCommand request)
    {
        if (request.Version != 1 || request.TaskId == Guid.Empty) return Status("invalid");
        var run = _history.FirstOrDefault(entry => entry.Request.TaskId == request.TaskId);
        if (run == _active || run?.Result is not { } archive) return Status("invalid");
        return await PythonDialogAsync(request.TaskId, async ct =>
        {
            var result = await _host.SaveAsync(archive, ct);
            if (result == "saved") run.Result = null;
            return Status(result);
        });
    }
}
