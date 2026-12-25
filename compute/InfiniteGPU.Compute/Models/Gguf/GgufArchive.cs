namespace InfiniteGPU.Compute.Models;

/// <summary>Local version of the same validated, offset-based index used by Hub range downloads.</summary>
public sealed class GgufArchive : IWeights
{
    private readonly Dictionary<string, WeightSlice> _index;
    public DecoderConfig Config { get; }
    public GgufHeader Metadata { get; }
    public IReadOnlyCollection<WeightSlice> Tensors => _index.Values;

    public GgufArchive(string file, GgufHeader header) : this([new(file, header)]) { }

    internal GgufArchive(IReadOnlyList<GgufVolume> volumes)
    {
        var all = Collect(volumes);
        Metadata = volumes[0].Header;
        Config = GgufDecoder.Bind(Metadata, all);
        _index = GgufDecoder.Index(all, volumes[0].File, Config).ToDictionary(t => t.Name, StringComparer.Ordinal);
    }

    internal static IReadOnlyList<GgufTensor> Collect(IReadOnlyList<GgufVolume> volumes)
    {
        if (volumes.Count == 0) throw GgufHeader.Invalid();
        var metadata = volumes[0].Header;
        int total = volumes.Sum(v => v.Header.Tensors.Count);
        var all = new List<GgufTensor>(total);
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < volumes.Count; i++)
        {
            var (file, header) = volumes[i];
            if (header.Number("split.no", 0) != i || header.Number("split.count", 1) != volumes.Count ||
                header.Number("split.tensors.count", volumes.Count == 1 ? total : -1) != total ||
                header.Text("general.architecture") is { } architecture && architecture != metadata.Architecture ||
                i != 0 && header.Tensors.Count == 0) throw GgufHeader.Invalid();
            foreach (var t in header.Tensors)
            {
                if (!names.Add(t.Name)) throw GgufHeader.Invalid();
                all.Add(t with { Volume = file });
            }
        }
        return all;
    }

    public static async Task<GgufArchive> OpenAsync(string path, int maxHeaderBytes, CancellationToken ct)
    {
        path = Path.GetFullPath(path);
        var set = GgufVolumeName.Parse(Path.GetFileName(path));
        var volumes = new GgufVolume[set.Count];
        for (int i = 0; i < volumes.Length; i++)
        {
            string file = set.Count == 1 ? path : Path.Combine(Path.GetDirectoryName(path)!, set.File(i));
            var header = await GgufHeader.ReadAsync(file, maxHeaderBytes, i == 0, ct);
            if (header.Number("split.count", 1) != set.Count) throw GgufHeader.Invalid();
            volumes[i] = new(file, header);
        }
        return new(volumes);
    }

    public WeightSlice Resolve(string name) => _index.TryGetValue(name, out var value)
        ? value : throw new InvalidDataException($"Missing GGUF tensor {name}.");
}
