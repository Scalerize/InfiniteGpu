namespace InfiniteGPU.Backend.Features.Auth.Commands;

public sealed record UpdateCurrentUserCommand(
    string UserId,
    string? FirstName,
    string? LastName
);
