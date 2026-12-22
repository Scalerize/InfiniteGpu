namespace InfiniteGPU.Backend.Features.Newsletter.Application;

internal enum EnrollmentOutcome
{
    Accepted,
    CreatedSuppressed,
    PreviouslyUnsubscribed,
    Invalid,
    Busy,
    Unavailable
}

internal sealed record EnrollmentResult(EnrollmentOutcome Outcome, Guid? ContactId = null);

internal interface INewsletterAudience
{
    Task<EnrollmentResult> JoinAsync(string email, bool optIn, Guid? initialContact, CancellationToken ct);
}

internal interface IRegistrationStore
{
    Task<bool> RequestInitialOptInAsync(Guid contactId, CancellationToken ct);
}

internal interface IRegistrationSignal
{
    void Notify();
}

internal sealed class Subscribe(INewsletterAudience audience, IRegistrationStore registrations, IRegistrationSignal signal)
{
    internal async Task<EnrollmentOutcome> HandleAsync(string email, CancellationToken ct)
    {
        var result = await audience.JoinAsync(email, true, null, ct);

        // Only a contact created by our registration worker without an initial opt-in can
        // take this path. An actual unsubscribe must survive future form submissions.
        if (result is { Outcome: EnrollmentOutcome.PreviouslyUnsubscribed, ContactId: { } id }
            && await registrations.RequestInitialOptInAsync(id, ct))
            signal.Notify();

        return result.Outcome;
    }
}
