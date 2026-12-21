using System.Text.Json.Serialization;

namespace InfiniteGPU.Backend.Features.Auth.Models;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateCurrentUserRequest(string? FirstName, string? LastName);
