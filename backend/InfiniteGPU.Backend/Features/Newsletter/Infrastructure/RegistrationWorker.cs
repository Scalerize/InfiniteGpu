using System.Diagnostics;
using System.Threading.Channels;
using InfiniteGPU.Backend.Features.Newsletter.Application;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Newsletter.Infrastructure;

internal sealed class RegistrationSignal : IRegistrationSignal
{
    // The database holds the work. A single hint suffices even for a burst of registrations.
    private readonly Channel<byte> ready = Channel.CreateBounded<byte>(1);

    public void Notify() => ready.Writer.TryWrite(0);

    internal async Task WaitAsync(TimeSpan interval, CancellationToken ct)
    {
        using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wake.CancelAfter(interval);
        try { await ready.Reader.ReadAsync(wake.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
    }
}

internal sealed partial class RegistrationWorker(IServiceScopeFactory scopes, RegistrationSignal signal,
    IOptions<NewsletterOptions> settings, ILogger<RegistrationWorker> logger) : BackgroundService
{
    // Allow time for the bounded HTTP operation and the final database write.
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!settings.Value.Enabled) return;
        var interval = TimeSpan.FromSeconds(settings.Value.PollSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await ProcessNextAsync(stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                // A failed final write is recovered when the lease expires.
                WorkerFailure(logger, ex.GetType().Name);
            }
            await signal.WaitAsync(interval, stoppingToken);
        }
    }

    internal async Task<bool> ProcessNextAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<RegistrationStore>();
        var claim = await store.ClaimAsync(Lease, ct);
        if (claim is null) return false;

        using var activity = new Activity("Newsletter.Registration").Start();
        var start = Stopwatch.GetTimestamp();
        Started(logger, claim.Attempt);
        EnrollmentResult result;
        try
        {
            var audience = scope.ServiceProvider.GetRequiredService<INewsletterAudience>();
            result = await audience.JoinAsync(claim.Email, claim.OptIn, claim.InitialContactId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // External exceptions can embed an address, URL, credentials or message body.
            AudienceFailure(logger, ex.GetType().Name);
            result = new EnrollmentResult(EnrollmentOutcome.Unavailable);
        }

        var delay = TimeSpan.FromSeconds(settings.Value.PollSeconds) * (1 << Math.Clamp(claim.Attempt - 1, 0, 4));
        if (!await store.FinishAsync(claim, result, delay, ct))
            LostLease(logger);
        else if (result.Outcome is EnrollmentOutcome.Busy or EnrollmentOutcome.Unavailable)
            Deferred(logger, result.Outcome, claim.Attempt, (int)delay.TotalSeconds);
        else
            Finished(logger, result.Outcome, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        return true;
    }

    [LoggerMessage(7380, LogLevel.Debug, "Starting account newsletter registration attempt {Attempt}")]
    private static partial void Started(ILogger logger, int attempt);

    [LoggerMessage(7381, LogLevel.Information, "Account newsletter registration ended with {Outcome} in {ElapsedMs} ms")]
    private static partial void Finished(ILogger logger, EnrollmentOutcome outcome, long elapsedMs);

    [LoggerMessage(7382, LogLevel.Warning, "Newsletter registration {Outcome} on attempt {Attempt}. Retry in {DelaySeconds} s")]
    private static partial void Deferred(ILogger logger, EnrollmentOutcome outcome, int attempt, int delaySeconds);

    [LoggerMessage(7383, LogLevel.Warning, "Discarded newsletter registration result after losing lease")]
    private static partial void LostLease(ILogger logger);

    [LoggerMessage(7384, LogLevel.Warning, "Newsletter audience unavailable after {ExceptionType}")]
    private static partial void AudienceFailure(ILogger logger, string exceptionType);

    [LoggerMessage(7385, LogLevel.Error, "Newsletter registration processing failed with {ExceptionType}")]
    private static partial void WorkerFailure(ILogger logger, string exceptionType);
}
