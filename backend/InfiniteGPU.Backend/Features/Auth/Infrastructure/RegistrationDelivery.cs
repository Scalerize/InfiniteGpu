using InfiniteGPU.Backend.Features.Auth.Commands;
using InfiniteGPU.Backend.Shared.Services;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Auth.Infrastructure;

internal enum RegistrationStatus { Sent, Cooldown, Unavailable }
internal readonly record struct RegistrationStart(RegistrationStatus Status, Guid ChallengeId = default, int ResendSeconds = 0);

internal sealed partial class RegistrationDelivery(RegistrationCodes codes, Func<IEmailSender> sender,
    IOptions<AuthOptions> options, ILogger<RegistrationDelivery> log)
{
    internal async Task<RegistrationStart> StartAsync(RegisterCommand account, CancellationToken ct)
    {
        var ticket = await codes.ReserveAsync(account, ct);
        if (ticket is null) return new(RegistrationStatus.Cooldown);

        var limits = options.Value;
        var text = $"""
            Use this code to create your InfiniteGPU account.

            {ticket.Code}

            It expires in {limits.RegistrationLifetimeMinutes} minutes. Do not share it.
            If you didn't request an account, you can ignore this email.
            """;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(limits.RegistrationDeliveryTimeoutSeconds));
        try
        {
            await sender().SendAsync(account.Email, "Verify your InfiniteGPU email", text, cancellationToken: timeout.Token);
            return new(RegistrationStatus.Sent, ticket.Id, limits.RegistrationCooldownSeconds);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is OperationCanceledException or HttpRequestException or InvalidOperationException or IOException)
        {
            DeliveryFailed(log);
            return new(RegistrationStatus.Unavailable);
        }
    }

    [LoggerMessage(7330, LogLevel.Warning, "The registration email could not be sent.")]
    private static partial void DeliveryFailed(ILogger log);
}
