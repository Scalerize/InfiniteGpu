using InfiniteGPU.Backend.Features.Pricing.Application;
using InfiniteGPU.Backend.Features.Pricing.Domain;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Backend.Features.Templates.Application;

internal readonly record struct PipelineRates(decimal Standard, decimal HighMemory, bool StandardOnly = false);
internal readonly record struct PipelineOffer(PipelineDevice Device, decimal MinimumHourly);

/// <summary>One ordered snapshot. Apply the offer cap after price and protocol eligibility,
/// including when a new cut changes the memory profile of the same request.</summary>
internal sealed class PipelineCapacity(IEnumerable<PipelineOffer> offers, int limit)
{
    private readonly PipelineOffer[] _ordered = offers.OrderByDescending(x => x.Device.MemoryBytes)
        .ThenByDescending(x => x.Device.DiskBytes).ThenBy(x => x.Device.Id).ToArray();

    internal PipelineDevice[] Devices(decimal hourly, long ceiling = 0, bool modern = false) =>
        _ordered.Where(o => o.MinimumHourly <= hourly && (!modern || o.Device.SupportsTensorSections))
            .Take(limit).Select(o => ceiling > 0 && o.Device.MemoryBytes > ceiling
                ? o.Device with { MemoryBytes = ceiling } : o.Device).ToArray();

    internal async Task<PipelineSchedule> PlanAsync(PipelineRates rates,
        Func<PipelineDevice[], decimal, long, Task<PipelineSchedule>> plan)
    {
        var first = await Place(rates.Standard);
        if (first.PeakBytes <= RateCard.StandardMemoryPerItem) return first;
        if (rates.StandardOnly) return await TryStandard() ?? first;
        if (rates.Standard == rates.HighMemory ||
            first.Decoder == null && _ordered.All(o => o.MinimumHourly <= rates.HighMemory)) return first;

        // A cheaper cohort may itself yield a smaller cut. That cut is still
        // admissible at the higher CPU rate. Never issue a quote on a PC that
        // dispatch will exclude under the final profile.
        if (_ordered.Any(o => o.MinimumHourly <= rates.HighMemory))
        {
            try { return await Place(rates.HighMemory); }
            catch (AdmissionException error) when (error.Status is 422 or 503)
            {
                if (await TryStandard() is { } smaller) return smaller;
                throw;
            }
        }

        // Try a bounded cut on the original fleet before queueing offline.
        return await TryStandard() ?? await Place(rates.HighMemory);

        async Task<PipelineSchedule?> TryStandard()
        {
            try
            {
                var capped = await Place(rates.Standard, RateCard.StandardMemoryPerItem);
                return capped.PeakBytes <= RateCard.StandardMemoryPerItem ? capped : null;
            }
            catch (AdmissionException error) when (error.Status is 422 or 503) { return null; }
        }

        async Task<PipelineSchedule> Place(decimal hourly, long ceiling = 0)
        {
            var devices = Devices(hourly, ceiling);
            try { return await plan(devices, hourly, ceiling); }
            catch (AdmissionException error) when (error.Status is 422 or 503 && devices.Length == limit)
            {
                // Preserve an ordinary v3 placement. Only retry if the first
                // window actually hid a PC capable of tensor sections.
                var modern = Devices(hourly, ceiling, modern: true);
                if (modern.Length <= devices.Count(d => d.SupportsTensorSections)) throw;
                return await plan(modern, hourly, ceiling);
            }
        }
    }
}
