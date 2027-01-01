using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Tools;

namespace InfiniteGPU.ClientBridge;

/// <summary>One instance per verified native session. No process, path or secret can
/// be specified by model arguments. Selection is checked against the local binding on every call.</summary>
public sealed class NativeTools(string origin, string account, IToolVault vault, IJavaScriptSandbox? sandbox)
{
    private readonly string _key = "tools.v1." + Hash(origin + "\n" + account);
    private readonly IJavaScriptSandbox? _sandbox = SelectSandbox(sandbox);
    private static IJavaScriptSandbox? SelectSandbox(IJavaScriptSandbox? runtime)
    {
#if DISABLE_JAVASCRIPT_TOOLS
        return null;
#else
        return runtime;
#endif
    }
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly Dictionary<Guid, CancellationTokenSource> _pending = [];
    private readonly Queue<Guid> _seen = new();
    private bool _foreground = true;
    private static readonly NativeToolJson Json = NativeToolJson.Default;

    private static string Hash(string data) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(data)));

    public void SetForeground(bool visible)
    {
        lock (_gate)
        {
            _foreground = visible;
            if (!visible)
                foreach (var item in _pending.Values) _ = item.CancelAsync();
        }
    }

    public async Task<JsonElement> InvokeAsync(string name, ToolCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var id = command.OperationId;
        if (id == Guid.Empty) throw new BridgeException(BridgeError.InvalidMessage);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(110));
        lock (_gate)
        {
            if (name == "tools:cancel")
            {
                if (_pending.TryGetValue(id, out var item)) _ = item.CancelAsync();
                return JsonSerializer.SerializeToElement(true, Json.Boolean);
            }
            if (!_foreground) throw new BridgeException(BridgeError.Disconnected);
            if (_pending.Count >= 12) throw new BridgeException(BridgeError.Busy);
            if (_seen.Contains(id) || !_pending.TryAdd(id, limit)) throw new BridgeException(BridgeError.Replay);
            _seen.Enqueue(id);
            if (_seen.Count > 128) _seen.Dequeue();
        }
        try
        {
            await _serial.WaitAsync(limit.Token).ConfigureAwait(false);
            try
            {
                var reply = await DispatchAsync(name, command, limit.Token).ConfigureAwait(false);
                limit.Token.ThrowIfCancellationRequested();
                return reply;
            }
            finally { _serial.Release(); }
        }
        finally { lock (_gate) _pending.Remove(id); }
    }

    private async Task<JsonElement> DispatchAsync(string name, ToolCommand command, CancellationToken ct)
    {
        var encrypted = await vault.ReadAsync(_key, ct).ConfigureAwait(false);
        var saved = encrypted == null ? new SavedTools([]) :
            JsonSerializer.Deserialize(encrypted, Json.SavedTools) ?? throw new BridgeException(BridgeError.Failed);
        switch (name, command)
        {
            case ("tools:list", { Change: null, Provider: null, Request: null }): break;
            case ("tools:search", { Change: null, Provider: { } choice, Request: null }):
                saved = await SearchAsync(choice, saved, ct).ConfigureAwait(false);
                break;
            case ("tools:manage", { Change: { } change, Provider: null, Request: null }):
                saved = await ManageAsync(change, saved, ct).ConfigureAwait(false);
                break;
            case ("tools:run", { Change: null, Provider: null, Request: { } request }):
                return JsonSerializer.SerializeToElement(await RunAsync(request, saved, ct).ConfigureAwait(false), Json.LocalResult);
            default: throw new BridgeException(BridgeError.InvalidMessage);
        }
        var result = JsonSerializer.SerializeToElement(Catalog(saved), Json.LocalCatalog);
        if (Encoding.UTF8.GetByteCount(result.GetRawText()) > 108 * 1024) throw new ToolException("The selected catalogs are too large.");
        if (name != "tools:list")
            await vault.WriteAsync(_key, JsonSerializer.Serialize(saved, Json.SavedTools), ct).ConfigureAwait(false);
        return result;
    }

    private async Task<SavedTools> SearchAsync(string choice, SavedTools saved, CancellationToken ct)
    {
        if (choice == "remove") return saved with { Provider = null, Key = null, CredentialId = null };
        string provider = choice switch
        {
            "brave" => "Brave Search (api.search.brave.com)",
            "exa" => "Exa (api.exa.ai)",
            _ => throw new BridgeException(BridgeError.InvalidMessage)
        };
        var key = await vault.PromptAsync("Search API key", $"Only {provider} will receive this key and search terms. " +
            "Your provider may charge for searches. Enter your own service key.", true, ct).ConfigureAwait(false);
        if (key == null) throw new OperationCanceledException();
        return saved with { Provider = choice, Key = SearchCredential.CheckKey(key), CredentialId = Guid.NewGuid().ToString("N") };
    }

    private async Task<SavedTools> ManageAsync(ServerChange change, SavedTools saved, CancellationToken ct)
    {
        static string CheckedName(string? name) =>
            name?.Trim() is { Length: > 0 and <= 60 } text && !text.Any(char.IsControl) ? text :
                throw new BridgeException(BridgeError.InvalidMessage);

        var servers = saved.Servers.ToList();
        SavedServer server;
        int index;
        if (change.Action == "add")
        {
            if (servers.Count >= 12 || change.ServerId != null || !Uri.TryCreate(change.Url, UriKind.Absolute, out var uri) ||
                servers.Any(item => item.Endpoint == uri) ||
                !string.IsNullOrEmpty(uri.Query) || change.Auth is not (null or "public" or "key" or "oauth"))
                throw new BridgeException(BridgeError.InvalidMessage);
            server = new SavedServer(Guid.NewGuid().ToString("N"), CheckedName(change.Name), PublicHttp.Validate(uri),
                change.Auth ?? "public", "disconnected", []);
            index = servers.Count;
            servers.Add(server);
        }
        else
        {
            index = servers.FindIndex(s => s.Id == change.ServerId);
            if (index < 0 || change.Url != null || change.Auth != null) throw new BridgeException(BridgeError.InvalidMessage);
            server = servers[index];
        }

        switch (change.Action)
        {
            case "rename":
                servers[index] = server with { Name = CheckedName(change.Name) };
                break;
            case "disconnect":
            case "remove":
                if (server.Grant != null) await server.Grant.RevokeAsync(ct).ConfigureAwait(false);
                if (change.Action == "remove") servers.RemoveAt(index);
                else servers[index] = server with { Bearer = null, Grant = null, Definitions = [], Status = "disconnected" };
                break;
            case "add":
            case "connect":
            case "refresh":
                if (change.Action != "refresh") server = server with { CredentialId = Guid.NewGuid().ToString("N") };
                if (change.Action != "refresh" && server.Auth == "key")
                {
                    var value = await vault.PromptAsync("Connect to MCP",
                        "Enter a service bearer key for " + server.Endpoint.AbsoluteUri +
                        ". Never enter your InfiniteGPU key.", true, ct).ConfigureAwait(false);
                    if (value == null) throw new OperationCanceledException();
                    server = server with { Bearer = SearchCredential.CheckKey(value) };
                }
                else if (change.Action != "refresh" && server.Auth == "oauth")
                {
                    var grant = await OAuthGrant.ConnectAsync(server.Endpoint, vault, ct).ConfigureAwait(false);
                    server = server with { Grant = grant, Bearer = grant.Token };
                }
                else if (change.Action == "refresh" && (server.Status == "disconnected" || server.Expired))
                    throw new ToolException("Reconnect this service.");
                try
                {
                    var definitions = await new ToolServer(server.Endpoint, server.Bearer).ListAsync(ct).ConfigureAwait(false);
                    servers[index] = server with { Definitions = definitions, Status = definitions.Length == 0 ? "empty" : "connected" };
                }
                catch (ToolException) { servers[index] = server with { Status = "unavailable", Definitions = [] }; }
                break;
            default: throw new BridgeException(BridgeError.InvalidMessage);
        }
        return saved with { Servers = [.. servers] };
    }

    private static string Alias(SavedServer server, ToolDefinition definition)
    {
        string name = definition.Function.Name.Replace('.', '_');
        return "mcp_" + Hash(server.Endpoint.AbsoluteUri + "\n" + definition.Function.Name)[..14] + "_" + name[..Math.Min(45, name.Length)];
    }

    private LocalCatalog Catalog(SavedTools saved)
    {
        LocalTool Bind(ToolDefinition definition, bool sensitive, string? server = null, string? unavailable = null,
            string? credentialId = null)
        {
            var schema = JsonSerializer.Serialize(definition, ToolsJson.Default.ToolDefinition);
            return new LocalTool(definition, Hash(_key + "\n" + server + "\n" + credentialId + "\n" + schema),
                sensitive, server, unavailable);
        }
        var tools = new List<LocalTool>
        {
            Bind(RequesterTools.WebSearch, false, unavailable: saved.Key == null ? "Add a search key in Settings." : null,
                credentialId: saved.CredentialId),
            Bind(RequesterTools.ReadPage, false),
            Bind(RequesterTools.JavaScript, true, unavailable: _sandbox?.Available == true ? null :
                "Isolated JavaScript is unavailable on this device.")
        };
        foreach (var server in saved.Servers)
        {
            if (server.Expired || server.Status != "connected") continue;
            foreach (var definition in server.Definitions)
            {
                var alias = Alias(server, definition);
                tools.Add(Bind(definition with { Function = definition.Function with { Name = alias } }, true, server.Id,
                    credentialId: server.CredentialId));
            }
        }
        return new LocalCatalog([.. tools], [.. saved.Servers.Select(s =>
            new LocalServer(s.Id, s.Name, s.Auth, s.Expired ? "disconnected" : s.Status))], saved.Provider);
    }

    private async Task<LocalResult> RunAsync(LocalCall request, SavedTools saved, CancellationToken ct)
    {
        if (request.ExchangeId.Length is 0 or > 128 || request.Call is not { Id.Length: > 0 and <= 128, Function: { } function } ||
            request.Call.Id.Any(char.IsControl) || request.ExchangeId.Any(char.IsControl))
            throw new BridgeException(BridgeError.InvalidMessage);
        string id = request.Call.Id;
        var binding = Catalog(saved).Tools.SingleOrDefault(tool => tool.SchemaId == request.SchemaId &&
            tool.Definition.Function.Name == function.Name && tool.Unavailable == null);
        string key = Hash(request.ExchangeId + "\n" + id);
        string fingerprint = Hash(request.SchemaId + "\n" + function.Name + "\n" + function.Arguments);
        string journal = _key + ".receipts";
        var wire = await vault.ReadAsync(journal, ct).ConfigureAwait(false);
        Receipt[] receipts = wire == null ? [] : JsonSerializer.Deserialize(wire, Json.ReceiptArray)
            ?? throw new BridgeException(BridgeError.Failed);
        if (receipts.FirstOrDefault(e => e.Key == key) is { } previous)
        {
            if (previous.Fingerprint != fingerprint) throw new BridgeException(BridgeError.Replay);
            return previous.Result;
        }

        async Task RecordAsync(LocalResult result)
        {
            // Write-ahead before dispatch. Loss of power or a dropped response never authorizes a retry.
            var entries = new List<Receipt> { new(key, fingerprint, result) };
            int length = result.Content.Length;
            foreach (var receipt in receipts)
            {
                length += receipt.Result.Content.Length;
                if (entries.Count == 32 || length > 65536) break;
                entries.Add(receipt);
            }
            await vault.WriteAsync(journal, JsonSerializer.Serialize(entries.ToArray(), Json.ReceiptArray), ct).ConfigureAwait(false);
        }

        if (!request.Approved || binding == null)
        {
            var refused = new LocalResult(id, "", "This tool is unavailable or not approved.");
            await RecordAsync(refused).ConfigureAwait(false);
            return refused;
        }
        await RecordAsync(new LocalResult(id, "", "Check the previous action before continuing.", true)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        LocalResult reply;
        try
        {
            ToolResult result;
            if (binding.ServerId != null)
            {
                var server = saved.Servers.Single(s => s.Id == binding.ServerId);
                var expected = server.Definitions.Single(d => Alias(server, d) == function.Name);
                var call = request.Call with { Function = function with { Name = expected.Function.Name } };
                result = await new ToolServer(server.Endpoint, server.Bearer)
                    .InvokeAsync(expected, call, Hash(request.ExchangeId), ct).ConfigureAwait(false);
            }
            else
            {
                SearchCredential? search = saved.Key == null ? null :
                    new SearchCredential(saved.Provider == "exa" ? SearchProvider.Exa : SearchProvider.Brave, saved.Key);
                result = await new RequesterTools(_sandbox, search).InvokeAsync(request.Call, ct).ConfigureAwait(false);
            }
            reply = new LocalResult(id, result.Content);
        }
        catch (ToolException error) { reply = new LocalResult(id, "", error.Message, error.Uncertain); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { reply = new LocalResult(id, "", "The tool could not complete this request.", binding.ServerId != null); }
        await RecordAsync(reply).ConfigureAwait(false);
        return reply;
    }
}
