namespace InfiniteGPU.Backend.Features.Auth.Commands;

public sealed record LoginCommand(
    string Email,
    string Password
);
