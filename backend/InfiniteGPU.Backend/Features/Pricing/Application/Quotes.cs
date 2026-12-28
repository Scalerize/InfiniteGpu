using System.Security.Cryptography;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace InfiniteGPU.Backend.Features.Pricing.Application;

internal sealed record QuoteRequest(string? Profile, int Items = 1, int InputTokens = 0, int OutputTokens = 0);
internal sealed record QuoteDto(string? QuoteId, DateTimeOffset? ExpiresAtUtc, string RateVersion, string Profile,
    string Unit, int Units, int OutputUnits, string MaximumUsd, string Currency, bool TransfersBilled)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public GuidanceQuote? Guidance { get; init; }
}

internal sealed record GuidanceQuote(int PairedStages, long PayloadBytes, long DuplicatedWeightBytes, string? Diagnostic = null);

internal sealed class QuoteSettings
{
    public int LifetimeMinutes { get; set; } = 10;
    public int Capacity { get; set; } = 10_000;
    public int RegionQuotesPerOwner { get; set; } = 32;
}

// Keep holds separate from unrelated ASP.NET caches so every entry has a bounded cost.
internal sealed class QuoteCache(IOptions<QuoteSettings> settings) : IDisposable
{
    internal TimeSpan Lifetime { get; } = TimeSpan.FromMinutes(settings.Value.LifetimeMinutes);
    internal MemoryCache Entries { get; } = new(new MemoryCacheOptions { SizeLimit = settings.Value.Capacity });
    public void Dispose() => Entries.Dispose();
}

internal sealed class Quotes(QuoteCache cache, TimeProvider time, RunContext scope, IOptions<RateCard> card)
{
    private sealed record Quote(string Binding, RunTarget Target, FrozenPrice Price, DateTimeOffset Expires);

    internal QuoteDto Preview(QuoteRequest input)
    {
        if (input.Items is < 1 or > 1000000) throw new ArgumentException("Invalid volume.");
        var price = input.Profile switch
        {
            "tokens" => card.Value.Tokens(input.InputTokens, input.OutputTokens, 1),
            "cpu" or "gpu" or "npu" or "training" => card.Value.Compute(input.Items, 1, 0,
                input.Profile == "gpu", input.Profile == "npu", input.Profile == "training"),
            _ => throw new ArgumentException("Choose a workload profile.")
        };
        return Describe(price, null, null);
    }

    internal QuoteDto Issue(FrozenPrice price, string binding)
    {
        var id = RandomNumberGenerator.GetHexString(48);
        var expires = time.GetUtcNow() + cache.Lifetime;
        price = scope.PriceForTarget(price);
        cache.Entries.Set(id, new Quote(binding, scope.Target, price, expires),
            new MemoryCacheEntryOptions().SetSize(1).SetAbsoluteExpiration(cache.Lifetime));
        if (!cache.Entries.TryGetValue(id, out _))
            throw new AdmissionException(503, "Quote capacity reached. Try again shortly.");
        return Describe(price, id, expires);
    }

    internal void Apply(string? id, string binding)
    {
        if (id == null) return;
        if (id.Length != 48 || !cache.Entries.TryGetValue<Quote>(id, out var result) || result == null ||
            result.Expires <= time.GetUtcNow() || result.Binding != binding || result.Target != scope.Target)
            throw new AdmissionException(409, "This quote expired or its inputs changed.");
        scope.Quote = result.Price;
    }

    private static QuoteDto Describe(FrozenPrice price, string? quoteId, DateTimeOffset? expiresAtUtc) =>
        new(quoteId, expiresAtUtc, price.Rates.Version, price.Profile, price.Unit, price.Limit, price.OutputLimit,
            FrozenPrice.Usd(price.Maximum), "USD", false);
}
