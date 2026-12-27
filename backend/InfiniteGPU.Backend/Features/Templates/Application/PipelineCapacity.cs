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

    private IEnumerable<PipelineDevice> Eligible(decimal hourly, bool modern) =>
        _ordered.Where(o => o.MinimumHourly <= hourly && (!modern || o.Device.SupportsTensorSections))
            .Select(o => o.Device);

    private static PipelineDevice Cap(PipelineDevice device, long ceiling) =>
        ceiling > 0 && device.MemoryBytes > ceiling ? device with { MemoryBytes = ceiling } : device;

    internal PipelineDevice[] Devices(decimal hourly, long ceiling = 0, bool modern = false) =>
        Eligible(hourly, modern).Take(limit).Select(d => Cap(d, ceiling)).ToArray();

    // The highest-memory offers need not authorize direct traffic. Preserve
    // the same price, snapshot and page limit, prioritising just two capable
    // devices and retaining the largest of the other offers for nearby stages.
    internal PipelineDevice[] GuidanceWindow(PipelineDevice[] devices, decimal hourly, long ceiling)
    {
        static bool Direct(PipelineDevice d) => d.Id != Guid.Empty && d.SupportsGuidance &&
            d.NetworkMbps > 0 && double.IsFinite(d.NetworkMbps);
        if (limit < 2 || devices.Length < limit || devices.Count(Direct) >= 2) return devices;
        var pair = Eligible(hourly, false).Where(Direct).DistinctBy(d => d.Id)
            .Take(2).Select(d => Cap(d, ceiling)).ToArray();
        return pair.Length == 2 ? pair.Concat(devices).DistinctBy(d => d.Id).Take(limit).ToArray() : devices;
    }

    internal async Task<PipelineSchedule> PlanAsync(PipelineRates rates,
        Func<PipelineDevice[], decimal, long, Task<PipelineSchedule>> plan,
        GuidancePreference guidance = GuidancePreference.Serial)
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
            if (guidance != GuidancePreference.Serial)
            {
                var direct = GuidanceWindow(devices, hourly, ceiling);
                if (!ReferenceEquals(direct, devices))
                {
                    try { return await plan(direct, hourly, ceiling); }
                    catch (AdmissionException error) when (guidance == GuidancePreference.PreferPair &&
                        error.Status is 422 or 503)
                    {
                        // A neighbouring stage may need a larger non-direct PC.
                        // Retry on the original page before declining this item.
                    }
                }
            }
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
