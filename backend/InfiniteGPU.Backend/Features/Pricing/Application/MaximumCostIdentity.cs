using System.Globalization;

namespace InfiniteGPU.Backend.Features.Pricing.Application;

internal static class MaximumCostIdentity
{
    // Decimal JSON preserves trailing zeros. Normalize spending ceilings only.
    internal static decimal? Normalize(decimal? amount) => amount is decimal value
        ? decimal.Parse(value.ToString("G29", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture)
        : null;
}
