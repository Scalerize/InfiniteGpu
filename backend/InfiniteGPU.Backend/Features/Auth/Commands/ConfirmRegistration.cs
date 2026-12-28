using System.Text.Json.Serialization;

namespace InfiniteGPU.Backend.Features.Auth.Commands;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfirmRegistration(RegisterCommand Account, Guid ChallengeId, string Code);
