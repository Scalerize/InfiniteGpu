namespace InfiniteGPU.Backend.Features.Auth.Domain;

internal sealed record AuthIdentity(string Id, string? UserName, string? Email, string? SecurityStamp);
internal sealed record ResetTarget(string Id, string Email, string? SecurityStamp);
