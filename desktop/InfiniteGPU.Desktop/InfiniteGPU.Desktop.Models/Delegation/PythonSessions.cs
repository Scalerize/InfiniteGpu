using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Runtime.Delegation;

namespace InfiniteGPU.Desktop.Services.Delegation;

/// <summary>Serializes drafts, quotes, executions and unsaved results on one desktop dispatcher.
/// Recreating a WebView reattaches to the same in-process history. Signing out revokes it.</summary>
internal sealed partial class PythonSessions(IPythonSessionHost host)
{
    private readonly IPythonSessionHost _host = host;
    // One interpreter and one outstanding review per window. Keep only a bounded number
    // of unsaved archives in memory. Neither user paths nor server quote IDs cross the bridge.
    private const int PythonResultSlots = 3;
    private readonly SemaphoreSlim _identityChange = new(1, 1);
    private string? _identity;
    private PythonDraft? _draft;
    private PythonSelection? _selection;
    private PythonDialog? _dialog;
    private PythonRun? _active;
    private Task _work = Task.CompletedTask;
    private readonly List<PythonRun> _history = [];

    private sealed record PythonRequest(int Version, Guid TaskId, string Target, string Mode, string Name);
    private sealed record PythonSelection(PythonRequest Request, RunTarget Target, LocalModuleBundle Model, Guid Id,
        DateTimeOffset Expires);
    private sealed record PythonValue(string Name, string? Json = null);
    private sealed record PythonSgd(int Epochs, float LearningRate);
    private sealed record PythonInputs(int Version, Guid TaskId, Guid ModelId, PythonValue[] Inputs, PythonSgd? Training = null);
    private sealed record PythonConfirmation(int Version, Guid TaskId, Guid QuoteId, bool Confirmed);
    private sealed record PythonCommand(int Version, Guid TaskId);
    private sealed record PythonList(int Version);
    private sealed record PythonDraft(PythonRequest Request, LocalModuleBundle Bundle, RegionOffer Offer, Guid LocalId, PythonSgd? Training);
    private sealed record PythonDialog(Guid TaskId, CancellationTokenSource Stop);
    private sealed class PythonRun(PythonRequest request, string maximum)
    {
        public PythonRequest Request { get; } = request;
        public string Maximum { get; } = maximum;
        public string State { get; set; } = "waiting";
        public RegionProgress Progress { get; set; }
        public CancellationTokenSource Stop { get; } = new();
        public byte[]? Result { get; set; }
    }

    private static readonly JsonSerializerOptions PythonJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private static JsonNode? Status(string status) => new JsonObject { ["status"] = status };

    internal bool Available => _host.Available;
    internal long AccountGeneration { get; private set; }

    internal Task<JsonNode?> PrepareAsync(JsonNode? data) =>
        CommandAsync<PythonRequest>(data, PreparePythonAsync);
    internal Task<JsonNode?> QuoteAsync(JsonNode? data, IReadOnlyList<object> files) =>
        CommandAsync<PythonInputs>(data, request => QuotePythonAsync(request, files));
    internal Task<JsonNode?> StartAsync(JsonNode? data) =>
        CommandAsync<PythonConfirmation>(data, StartPythonAsync);
    internal Task<JsonNode?> SaveAsync(JsonNode? data) =>
        CommandAsync<PythonCommand>(data, SavePythonAsync);
    internal Task<JsonNode?> CancelAsync(JsonNode? data) =>
        CommandAsync<PythonCommand>(data, CancelPythonAsync);
    internal Task<JsonNode?> ListAsync(JsonNode? data) =>
        CommandAsync<PythonList>(data, ListPythonAsync);

    private async Task<JsonNode?> CommandAsync<T>(JsonNode? data, Func<T, Task<JsonNode?>> action) where T : class
    {
        if (_host.Closing || !_host.HasAccess) return Status("denied");
        try
        {
            if (data is not JsonObject || data.Deserialize<T>(PythonJson) is not { } request)
                return Status("invalid");
            return await action(request);
        }
        catch (OperationCanceledException) { return Status("canceled"); }
        catch (TimeoutException) { return Status("timeout"); }
        catch (UnauthorizedAccessException) { return Status("denied"); }
        catch (NotSupportedException) { return Status("unsupported"); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        {
            return Status("invalid");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Delegation request failed with {ex.GetType().Name}.");
            return Status("failed");
        }
    }

    // WebView messages can overlap while an account changes. Revoke the old account
    // immediately and join its work before replacing the native credential.
    internal async Task UpdateAccountAsync(string? token)
    {
        var stamp = string.IsNullOrWhiteSpace(token) ? null :
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim())));
        await _identityChange.WaitAsync();
        try
        {
            if (_host.Closing) throw new OperationCanceledException();
            if (stamp != _identity) await ClearAsync();
            if (_host.Closing) throw new OperationCanceledException();
            await _host.UpdateAccountAsync(token);
            if (!_host.Closing) _identity = stamp;
        }
        finally
        {
            _identityChange.Release();
            if (_history.Count != 0) NotifyPythonProgress();
        }
    }

    internal void DiscardReview()
    {
        _selection = null;
        _draft = null;
        _dialog?.Stop.Cancel();
    }

    internal async Task ClearAsync()
    {
        AccountGeneration++;
        _identity = null;
        _history.Clear();
        DiscardReview();
        if (_active is { } run) await run.Stop.CancelAsync();
        await _work;
    }

    private async Task<JsonNode?> PythonDialogAsync(Guid taskId, Func<CancellationToken, Task<JsonNode?>> action)
    {
        if (_identity == null || _identityChange.CurrentCount == 0) return Status("denied");
        if (!_host.TryOpenDialog()) return Status("busy");
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(_host.Lifetime);
            stop.CancelAfter(TimeSpan.FromMinutes(10));
            _dialog = new(taskId, stop);
            return await action(stop.Token);
        }
        finally
        {
            _dialog = null;
            _host.EndDialog();
        }
    }

    private void NotifyPythonProgress()
    {
        if (_identity != null) _host.NotifyProgress();
    }
}
