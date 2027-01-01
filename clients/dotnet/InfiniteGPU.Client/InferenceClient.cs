using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Client;

/// <summary>One credential and API origin. No automatic replay of submissions or tool actions.</summary>
public sealed partial class InferenceClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _key;
    private readonly ToolKit _kit;
    private readonly ClientOptions _options;
    private readonly TimeSpan _toolTimeout;
    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false, MaxDepth = 32
    };

    public InferenceClient(Uri baseUrl, string apiKey, ToolKit tools,
        Func<ToolCall, CancellationToken, ValueTask<bool>> approve, HttpMessageHandler? transport = null)
        : this(baseUrl, apiKey, tools, Adapt(approve), transport) { }

    private static ClientOptions Adapt(Func<ToolCall, CancellationToken, ValueTask<bool>> approve)
    {
        ArgumentNullException.ThrowIfNull(approve);
        return new((proposal, token) => approve(proposal.Call, token));
    }

    public InferenceClient(Uri baseUrl, string apiKey, ToolKit tools, ClientOptions options, HttpMessageHandler? transport = null)
    {
        if (!baseUrl.IsAbsoluteUri || baseUrl.Scheme != "https" && !(baseUrl.Scheme == "http" && baseUrl.IsLoopback) ||
            baseUrl.UserInfo != "" || baseUrl.Query != "" || baseUrl.Fragment != "" || string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("Use the trusted HTTPS /v1 endpoint and a server-side InfiniteGPU key.");
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(options.Approve);
        _toolTimeout = options.ToolTimeout ?? TimeSpan.FromSeconds(60);
        if (_toolTimeout <= TimeSpan.Zero || _toolTimeout > TimeSpan.FromHours(1))
            throw new ArgumentOutOfRangeException(nameof(options), "Choose a positive per-action timeout up to one hour.");
        _http = new HttpClient(transport ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(baseUrl.AbsoluteUri.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromMinutes(5), MaxResponseContentBufferSize = 4 << 20
        };
        _key = apiKey;
        _kit = tools;
        _options = options;
    }

    public event Action<string>? Progress;
    public event Action<ExchangeEvent>? Changed;

    public void Dispose() => _http.Dispose();

    private void Publish(Checkpoint state, ExchangeStage stage, string? call = null)
    {
        Changed?.Invoke(new(state.Id, stage, state.RemoteId, call));
        if (stage == ExchangeStage.Inferring) Progress?.Invoke("inference");
        if (stage == ExchangeStage.Proposed) Progress?.Invoke("tools");
        if (stage == ExchangeStage.Waiting && state.RunId != null) Progress?.Invoke($"runs/{state.RunId:D}");
    }

    /// <summary>Request exactly one inference. The caller owns any returned tool calls.</summary>
    public async Task<InferenceReply> ChatOnceAsync(string model, string prompt, decimal? maxCostUsd = null,
        CancellationToken ct = default)
    {
        var state = New(model, null, prompt, maxCostUsd);
        var tools = await SelectAsync(state, ct);
        try
        {
            var reply = await ChatStepAsync(state, tools, null, ct);
            if (reply.ToolCalls != null) ToolKit.Validate(reply.ToolCalls, tools, _key);
            return reply;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CancelAsync(state);
            throw;
        }
    }

    public Task<string> ChatAsync(string model, string prompt, decimal? maxCostUsd = null, CancellationToken ct = default) =>
        StartAsync(New(model, null, prompt, maxCostUsd), ct);

    public Task<string> TemplateAsync(Guid templateId, string prompt, decimal? maxCostUsd = null, CancellationToken ct = default) =>
        StartAsync(New(null, templateId, prompt, maxCostUsd), ct);

    /// <summary>Bind the same additional inputs to each quote, admission and continuation, including multimodal inputs.</summary>
    public Task<string> TemplateAsync(Guid templateId, string prompt, IReadOnlyDictionary<string, JsonElement> additionalInputs,
        decimal? maxCostUsd = null, CancellationToken ct = default)
    {
        var state = New(null, templateId, prompt, maxCostUsd);
        state.AdditionalInputs = new(StringComparer.Ordinal);
        foreach (var (name, value) in additionalInputs)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Equals("prompt", StringComparison.OrdinalIgnoreCase) ||
                ToolKit.Sensitive(name, _key) || ToolKit.Sensitive(value, _key))
                throw new ArgumentException("Supply additional published inputs without credentials or a second prompt.");
            state.AdditionalInputs.Add(name, value.Clone());
        }
        return StartAsync(state, ct);
    }

    private Checkpoint New(string? model, Guid? template, string prompt, decimal? maximum)
    {
        if (template == Guid.Empty || template == null && string.IsNullOrWhiteSpace(model) ||
            string.IsNullOrWhiteSpace(prompt) || maximum is < 0 or > 100000 || template == null && maximum == 0 ||
            ToolKit.Sensitive(prompt, _key) || model != null && ToolKit.Sensitive(model, _key))
            throw new ArgumentException("Check the model, per-inference limit and prompt. Remove any credentials.");
        return new() { Id = Guid.NewGuid(), Model = model, TemplateId = template, Maximum = maximum, Messages = [new("user", prompt)] };
    }

    private async Task<string> StartAsync(Checkpoint state, CancellationToken ct)
    {
        using var lease = _options.Journal?.Open(_http.BaseAddress!, _key, state.Id);
        if (lease?.Exists == true) throw new IOException("An exchange with this identifier already exists.");
        return await ContinueAsync(state, lease, false, ct);
    }

    /// <summary>Resume only on explicit request. An in-flight action requires independent reconciliation first.</summary>
    public async Task<string> ResumeAsync(Guid exchangeId, CancellationToken ct = default)
    {
        using var lease = Open(exchangeId);
        var state = await lease.ReadAsync(ct);
        return await ContinueAsync(state, lease, true, ct);
    }

    /// <summary>Record the independently verified result of an uncertain action. No network request is made.</summary>
    public async Task ReconcileAsync(Guid exchangeId, ToolResult verified, CancellationToken ct = default)
    {
        using var lease = Open(exchangeId);
        var state = await lease.ReadAsync(ct);
        if (state.InFlight is not { } id || state.Pending?.Calls?[state.Results.Count].Id != id)
            throw new InvalidOperationException("No outstanding action to reconcile.");
        ToolKit.Validate(verified, id, _key);
        state.Results.Add(verified);
        state.InFlight = null;
        await lease.SaveAsync(state);
    }

    public void Forget(Guid exchangeId)
    {
        using var lease = Open(exchangeId);
        lease.Forget();
    }

    private ExchangeJournal.Lease Open(Guid id) =>
        (_options.Journal ?? throw new InvalidOperationException("Configure an exchange journal for recovery."))
            .Open(_http.BaseAddress!, _key, id);

    private static Task SaveAsync(Checkpoint state, ExchangeJournal.Lease? lease) =>
        lease?.SaveAsync(state) ?? Task.CompletedTask;

    private async Task<string> ContinueAsync(Checkpoint state, ExchangeJournal.Lease? lease, bool resume, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            Publish(state, resume ? ExchangeStage.Resuming : ExchangeStage.Preparing);
            if (state.Finished != null) return state.Finished;
            if (state.InFlight != null) throw new UnknownToolOutcomeException(state.Id, state.InFlight);
            var tools = await SelectAsync(state, ct);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (state.Pending == null)
                {
                    Publish(state, ExchangeStage.Inferring);
                    var reply = state.TemplateId == null
                        ? await ChatStepAsync(state, tools, lease, ct)
                        : await TemplateStepAsync(state, tools, lease, ct);
                    if (reply.ToolCalls == null)
                    {
                        if (reply.Content == null || ToolKit.Sensitive(reply.Content, _key))
                            throw new InvalidDataException("Unsafe or empty model response.");
                        // Keep only the final answer and its exchange identity after completion.
                        var final = new Checkpoint { Id = state.Id, Messages = [], Finished = reply.Content };
                        await SaveAsync(final, lease);
                        Publish(state, ExchangeStage.Completed);
                        return reply.Content;
                    }
                    ToolKit.Validate(reply.ToolCalls, tools, _key);
                    if (reply.ToolCalls.Any(call => state.Messages.Any(m => m.ToolId == call.Id) ||
                        state.Previous?.Results.Any(r => r.ToolCallId == call.Id) == true))
                        throw new InvalidDataException("A previous tool call identifier was reused.");
                    if (reply.Content != null && ToolKit.Sensitive(reply.Content, _key))
                        throw new InvalidDataException("Unsafe assistant content.");
                    state.Pending = new Message("assistant", reply.Content, reply.ToolCalls);
                    await SaveAsync(state, lease);
                }
                await ExecuteAsync(state, tools, lease, ct);
                if (state.TemplateId != null) state.Previous = new(state.RunId!.Value, [.. state.Results]);
                else Append(state);
                state.Results.Clear();
                state.Pending = null;
                state.Replay = state.Quote = state.ChatId = null;
                state.RunId = null;
                await SaveAsync(state, lease);
                Publish(state, ExchangeStage.Continuing);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (state.Pending == null) await CancelAsync(state);
            Publish(state, state.InFlight == null ? ExchangeStage.Cancelled : ExchangeStage.OutcomeUnknown, state.InFlight);
            throw;
        }
        catch
        {
            Publish(state, state.InFlight == null ? ExchangeStage.Failed : ExchangeStage.OutcomeUnknown, state.InFlight);
            throw;
        }
    }

    private async Task ExecuteAsync(Checkpoint state, Dictionary<string, ToolKit.Entry> tools,
        ExchangeJournal.Lease? lease, CancellationToken ct)
    {
        var calls = state.Pending!.Calls!;
        var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(calls.Select(c => c.Function), Wire)));
        if (state.LastBatch == hash) Publish(state, ExchangeStage.RepeatedAction);
        state.LastBatch = hash;
        Publish(state, ExchangeStage.Proposed);
        while (state.Results.Count < calls.Length)
        {
            ct.ThrowIfCancellationRequested();
            var call = calls[state.Results.Count];
            var tool = tools[call.Function.Name];
            Publish(state, ExchangeStage.Approving, call.Id);
            var proposal = new ToolAuthorization(state.Id, tool.Origin, tool.OriginalName, tool.Definition, call);
            bool approved = await _options.Approve(proposal, ct).AsTask().WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            ToolResult result;
            if (approved)
            {
                // Commit intent before dispatch. A crash or uncertain reply cannot trigger a second execution.
                state.InFlight = call.Id;
                await SaveAsync(state, lease);
                Publish(state, ExchangeStage.Executing, call.Id);
                ct.ThrowIfCancellationRequested();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(_toolTimeout);
                result = await tool.Handler(state.Id, call, timeout.Token).WaitAsync(timeout.Token);
                ToolKit.Validate(result, call.Id, _key);
            }
            else result = new(call.Id, "Declined by the caller.");
            state.Results.Add(result);
            state.InFlight = null;
            await SaveAsync(state, lease);
            Publish(state, approved ? ExchangeStage.ResultReady : ExchangeStage.Declined, call.Id);
        }
    }

    private void Append(Checkpoint state)
    {
        var history = state.Messages;
        if (state.ContextBytes == 0) state.ContextBytes = JsonSerializer.SerializeToUtf8Bytes(history, Wire).Length;
        int previous = history.Count;
        history.Add(state.Pending!);
        foreach (var value in state.Results) history.Add(new("tool", value.Content, null, value.ToolCallId));
        // Never split a call/result group or remove the prompt or the most recent group.
        int bytes = state.ContextBytes;
        for (int i = previous; i < history.Count; ++i) bytes += JsonSerializer.SerializeToUtf8Bytes(history[i], Wire).Length + 1;
        int first = 1;
        while ((history.Count - first + 1 > 240 || bytes > 24576) && history[first].Calls is { Length: var n } &&
            history.Count > first + n + 1)
        {
            for (int i = 0; i <= n; ++i) bytes -= JsonSerializer.SerializeToUtf8Bytes(history[first++], Wire).Length + 1;
        }
        state.ContextBytes = bytes;
        if (first > 1)
        {
            history.RemoveRange(1, first - 1);
            Publish(state, ExchangeStage.ContextReduced);
        }
    }
}
