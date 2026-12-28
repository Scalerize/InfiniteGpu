using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Runtime.Delegation;

/// <summary>One local, non-serializable offer per source and account. A quote alone cannot send tensors.</summary>
public sealed class RegionOffer
{
    private readonly RegionApi _api;
    private readonly RegionBudget _budget;
    private int _accepted;
    public RegionQuoteRequest Limits { get; }
    public RegionQuoteDto Quote { get; }

    internal RegionOffer(RegionApi api, RegionQuoteRequest limits, RegionQuoteDto quote, RegionBudget budget)
    {
        _api = api;
        _budget = budget;
        Limits = limits;
        Quote = quote;
    }

    public RemoteRegionSession Accept(string approvedScope, RunTarget target, decimal approvedMaximum,
        int maxOperations, Action<RegionProgress> progress, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (approvedScope != Limits.ScopeSha256 || target != Quote.Target || approvedMaximum != _budget.Maximum ||
            maxOperations < 1 || maxOperations > Quote.MaxOperations || Quote.ExpiresAtUtc <= DateTimeOffset.UtcNow)
            throw new InvalidOperationException("The approved scope or budget no longer matches the offer.");
        if (Interlocked.Exchange(ref _accepted, 1) != 0) throw new InvalidOperationException("Offer already used.");
        return new RemoteRegionSession(_api, Limits, Quote, _budget, maxOperations, progress, ct);
    }
}

public readonly record struct RegionProgress(int Calls, int Operations, long ReservedBytes, decimal EstimatedCost);
