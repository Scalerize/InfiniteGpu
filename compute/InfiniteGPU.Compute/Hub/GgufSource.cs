using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

public record GgufShard(string Remote, long Bytes, long TableOffset, long DataOffset, int Alignment, int Count)
{
    // Count is the physical directory length. Some entries expose several disjoint
    // projections to the scheduler. Those views never add a byte to the volume.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int ExtraViews { get; init; }

    internal static GgufShard From(PipelineFile file, GgufHeader header) =>
        new(file.Remote, file.Bytes, header.TableOffset, header.DataOffset,
            header.Number("general.alignment", 32), header.Tensors.Count);

    internal void Validate(int maxHeader, bool metadataOnly)
    {
        if (string.IsNullOrEmpty(Remote) || !InfiniteGPU.Contracts.Models.HubReference.Relative(Remote) || Remote.Contains('/') ||
            !Remote.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || TableOffset < 24 ||
            DataOffset < TableOffset || DataOffset > maxHeader || DataOffset > Bytes ||
            Alignment <= 0 || (Alignment & (Alignment - 1)) != 0 || DataOffset % Alignment != 0 ||
            Count < 0 || Count == 0 && !metadataOnly || ExtraViews < 0 || ExtraViews > 2L * Count ||
            Count > 0 && (DataOffset == TableOffset || DataOffset == Bytes))
            throw GgufHeader.Invalid();
    }
}

/// <summary>Compact pinned source. The tensor map uses logical WeightLayout order, independent of file order.</summary>
public sealed record GgufSource(string Remote, long Bytes, long TableOffset, long DataOffset, int Alignment, int Count)
    : GgufShard(Remote, Bytes, TableOffset, DataOffset, Alignment, Count)
{
    internal const string LocalName = "model.gguf";
    public GgufShard[] Additional { get; init; } = [];
    public ushort[] TensorVolumes { get; init; } = [];

    internal static string Name(int index) => index == 0 ? LocalName :
        FormattableString.Invariant($"model-{index:D5}.gguf");
    internal GgufShard Shard(int index) => index == 0 ? this : Additional[index - 1];

    internal GgufShard? Find(string name)
    {
        if (name == LocalName) return this;
        if (Additional.Length == 0 || name.Length != 16 || !name.StartsWith("model-", StringComparison.Ordinal) ||
            !name.EndsWith(".gguf", StringComparison.Ordinal) ||
            !int.TryParse(name.AsSpan(6, 5), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out int index) || index < 1 || index > Additional.Length)
            return null;
        return Shard(index);
    }

    internal void Validate(HubRevision model)
    {
        if (Additional == null || TensorVolumes == null || model.Sharded != (Additional.Length != 0) ||
            Additional.Length >= model.ReadPolicy.MaxFiles || Additional.Length >= ushort.MaxValue ||
            model.Sources != null || model.CompatibleTokenizer || model.Config.Storage?.IsGguf != true ||
            model.VocabularyBytes <= 0 || model.VocabularyBytes > model.ReadPolicy.MaxMetadataBytes)
            throw GgufHeader.Invalid();
        Validate(model.ReadPolicy.MaxHeaderBytes, Additional.Length > 0);
        string? selected = HubLocation.Parse(model.Repository).Checkpoint;
        var set = GgufVolumeName.Parse(Remote);
        if (set.Part != 0 || set.Count != 1 + Additional.Length) throw GgufHeader.Invalid();
        int tensors = model.Config.Storage.Encodings.Length;
        if (Additional.Length == 0)
        {
            if ((long)Count + ExtraViews != tensors || TensorVolumes.Length != 0 || selected != null && selected != Remote)
                throw GgufHeader.Invalid();
            return;
        }
        if (TensorVolumes.Length != tensors) throw GgufHeader.Invalid();
        var counts = new int[set.Count];
        foreach (int i in TensorVolumes)
        {
            if (i >= counts.Length) throw GgufHeader.Invalid();
            counts[i]++;
        }
        bool found = selected == null;
        for (int i = 0; i < set.Count; i++)
        {
            var shard = Shard(i) ?? throw GgufHeader.Invalid();
            if (i > 0) shard.Validate(model.ReadPolicy.MaxHeaderBytes, false);
            if (shard.Remote != set.File(i) || (long)shard.Count + shard.ExtraViews != counts[i]) throw GgufHeader.Invalid();
            found |= selected == shard.Remote;
        }
        if (!found) throw GgufHeader.Invalid();
    }

    internal static Func<long, Memory<byte>, CancellationToken, Task> View(byte[] data, long start) =>
        (offset, memory, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            data.AsMemory(checked((int)(offset - start)), memory.Length).CopyTo(memory);
            return Task.CompletedTask;
        };
}
