namespace InfiniteGPU.Backend.Features.Auth.Commands;

public sealed record RegisterCommand(
    string UserName,
    string Email,
    string Password,
    bool SubscribeToNewsletter = false,
    string? AcquisitionCode = null
);
