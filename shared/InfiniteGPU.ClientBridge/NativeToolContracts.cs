using System.Text.Json.Serialization;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.ClientBridge;

/// <summary>Storage keys are opaque and include both the service origin and verified user.
/// Values contain secrets. Implementations must encrypt them with platform services.</summary>
public interface IToolVault
{
    Task<string?> ReadAsync(string key, CancellationToken ct);
    Task WriteAsync(string key, string value, CancellationToken ct);
    Task<string?> PromptAsync(string title, string message, bool password, CancellationToken ct);
}

public sealed record ToolCommand(Guid OperationId, ServerChange? Change = null,
    string? Provider = null, LocalCall? Request = null);
public sealed record ServerChange(string Action, string? ServerId = null, string? Name = null, string? Url = null, string? Auth = null);
public sealed record LocalCall(string ExchangeId, ToolCall Call, string SchemaId, bool Approved);
internal sealed record LocalResult(string ToolCallId, string Content, string? Error = null, bool? Uncertain = null);
internal sealed record LocalTool(ToolDefinition Definition, string SchemaId, bool Sensitive,
    string? ServerId = null, string? Unavailable = null);
internal sealed record LocalServer(string Id, string Name, string Auth, string Status);
internal sealed record LocalCatalog(LocalTool[] Tools, LocalServer[] Servers, string? SearchProvider = null);

internal sealed record SavedServer(string Id, string Name, Uri Endpoint, string Auth, string Status,
    ToolDefinition[] Definitions, string? Bearer = null, OAuthGrant? Grant = null, string? CredentialId = null)
{
    internal bool Expired => Grant?.Expires <= DateTimeOffset.UtcNow;
    public override string ToString() => nameof(SavedServer);
}
internal sealed record SavedTools(SavedServer[] Servers, string? Provider = null, string? Key = null, string? CredentialId = null)
{
    public override string ToString() => nameof(SavedTools);
}
internal sealed record Receipt(string Key, string Fingerprint, LocalResult Result);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, AllowDuplicateProperties = false,
    MaxDepth = 28, RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(SavedTools))]
[JsonSerializable(typeof(LocalCatalog))]
[JsonSerializable(typeof(LocalResult))]
[JsonSerializable(typeof(Receipt[]))]
[JsonSerializable(typeof(bool))]
internal partial class NativeToolJson : JsonSerializerContext;
