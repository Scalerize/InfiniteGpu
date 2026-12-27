using Google.Protobuf;
using InfiniteGPU.PartitionTests;

namespace InfiniteGPU.OnnxClusterTests;

/// <summary>One local provider process per simulated PC. Join its process samples to committed SQL leases.</summary>
internal sealed class ArchitectureProfile
{
    private readonly IReadOnlyList<ProviderProcess> _providers;
    private readonly long[] _received, _sent;
    internal ModelCase? Data { get; }
    internal static bool Generation(string name) =>
        name is "generation-causal" or "generation-seq2seq" or "generation-image" or "generation-audio";

    private ArchitectureProfile(ModelCase? data, IReadOnlyList<ProviderProcess> providers)
    {
        Data = data;
        _providers = providers;
        _received = new long[providers.Count];
        _sent = new long[providers.Count];
    }

    internal static async Task<ArchitectureProfile> OpenAsync(string? architecture, string fixtures,
        IReadOnlyList<ProviderProcess> providers, CancellationToken token)
    {
        if (architecture == null) return new(null, providers);
        if (ModelCase.IsQuantized(architecture)) return new(ModelCase.Quantized(architecture), providers);
        if (Generation(architecture))
            return new(await ModelCase.GenerationAsync(fixtures, architecture, token), providers);
        bool move = architecture == "recurrence-migration";
        var fixture = ArchitectureFixture.Create(move ? "recurrence" : architecture);
        var files = ModelCase.InputFiles(fixture.Inputs);
        var expected = fixture.Expected.ToDictionary(output => output.Name, output =>
        {
            var value = output.AsTensor<float>();
            return new ModelCase.Reference(value.Dimensions.ToArray(), value.ToArray());
        });
        return new(new(architecture, fixture.Program.ToByteArray(), files, expected,
            move ? 1 : ArchitectureFixture.Batches), providers);
    }

    internal async Task BeginAsync(CancellationToken ct)
    {
        var baseline = await Task.WhenAll(_providers.Select(provider => provider.MeasureAsync(ct)));
        if (baseline.Any(pc => pc.Received != 0 || pc.Sent != 0))
            throw new InvalidDataException("A provider transferred artifacts outside the measured lease window.");
    }

    internal async Task ReportAsync(Requester.Lease[] leases, string model, string split,
        TimeSpan wallTime, CancellationToken ct)
    {
        var readings = await Task.WhenAll(_providers.Select(provider => provider.MeasureAsync(ct)));
        if (ModelCase.IsQuantized(model) && split == "Inputs")
            VerifyInputReads(readings);
        int matched = 0;
        for (int i = 0; i < _providers.Count; i++)
        {
            var provider = _providers[i];
            var pc = readings[i];
            var local = leases.Where(lease => lease.DeviceIdentifier == provider.Device).ToArray();
            if (local.Length == 0) continue;
            matched += local.Length;
            var runs = local.Where(lease => lease.ExecutionStageId.HasValue)
                .Select(lease => (lease.ReleasedAtUtc!.Value - lease.AcquiredAtUtc).TotalMilliseconds).ToArray();
            var compiler = local.Where(lease => !lease.ExecutionStageId.HasValue)
                .Sum(lease => (lease.ReleasedAtUtc!.Value - lease.AcquiredAtUtc).TotalMilliseconds);
            if (pc.Received <= 0 || pc.Sent <= 0 || pc.Gets <= 0 || pc.Puts <= 0 || pc.Samples < 1 || pc.PeakBytes <= 0 ||
                runs.Any(elapsed => elapsed < 0) || compiler < 0)
                throw new InvalidDataException("Incomplete transfer, resident memory or timing samples.");
            _received[i] += pc.Received;
            _sent[i] += pc.Sent;
            var npy = pc.Numpy;
            if (npy.Bytes > pc.Received || npy.Bytes > npy.LogicalBytes || npy.PrefixBytes > npy.Bytes ||
                npy.Ranges > npy.Gets || npy.Gets > pc.Gets || npy.Files > npy.Gets)
                throw new InvalidDataException("Inconsistent original file measurements.");
            string durations = runs.Length == 0 ? "-" : string.Join('/', runs.Select(ms => ms.ToString("F2")));
            Console.WriteLine($"PC rank={i + 1} pid={provider.Id} local={local[0].PersonalOnly} model={model} split={split} " +
                $"wallMs={wallTime.TotalMilliseconds:F2} runs={runs.Length} meanMs={runs.DefaultIfEmpty().Average():F2} " +
                $"maxMs={runs.DefaultIfEmpty().Max():F2} compileMs={compiler:F2} readBytes={pc.Received} writeBytes={pc.Sent} " +
                $"peakBytes={pc.PeakBytes} workerPeakBytes={pc.WorkerPeakBytes} samples={pc.Samples} " +
                $"gets={pc.Gets} puts={pc.Puts} desktopCpuMs={pc.DesktopCpuMs:F2} " +
                $"desktopAlloc={pc.DesktopAllocationBytes} leaseMs={durations} cachePeakBytes={pc.CachePeakBytes}" +
                $" npyLogicalBytes={npy.LogicalBytes} npyBytes={npy.Bytes} npyFiles={npy.Files} npyGets={npy.Gets}" +
                $" npyRanges={npy.Ranges} npyPrefixBytes={npy.PrefixBytes}" +
                (pc.RepositoryRanges == 0 ? "" : $" rangeBytes={pc.RepositoryBytes} ranges={pc.RepositoryRanges} " +
                    $"duplicateBytes={pc.DuplicateRangeBytes}"));
        }
        if (matched != leases.Length) throw new InvalidDataException("An assignment did not match a desktop.");
    }

    private void VerifyInputReads(ProviderProcess.Measurement[] readings)
    {
        // The compiler reads both complete files. Each assignment then reads
        // the seven-element shared bias, the X header and its assigned rows.
        var sample = Data ?? throw new InvalidDataException("Missing example.");
        int batches = sample.Batches;
        long logical = readings.Sum(pc => pc.Numpy.LogicalBytes);
        long transferred = readings.Sum(pc => pc.Numpy.Bytes);
        long prefixes = readings.Sum(pc => pc.Numpy.PrefixBytes);
        if (logical != sample.Files.Values.Sum(file => file.LongLength) * (batches + 1) ||
            readings.Sum(pc => pc.Numpy.Ranges) != 2 * batches || prefixes <= 0 || prefixes % batches != 0 ||
            logical - transferred != (batches - 1) * (sample.Files["x"].LongLength - prefixes / batches))
            throw new InvalidDataException("Expected one contiguous X row interval per shard.");
    }

    internal void VerifyTotals(IReadOnlyList<ProviderProcess.Summary> summaries)
    {
        for (int i = 0; i < _providers.Count; i++)
        {
            var total = summaries.Single(summary => summary.Id == _providers[i].Id);
            if (total.Received != _received[i] || total.Sent != _sent[i])
                throw new InvalidDataException("Per-plan measurements differed from full provider transfers.");
        }
    }
}
