using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InfiniteGPU.Compute.Models;

/// <summary>One logical row table per selected decoder layer. Partition numbers describe
/// consecutive rows, regardless of tensor order or which SafeTensors file holds each part.</summary>
public sealed record PerLayerEmbedding(int[] Layers, int Order, int HeadsPerOrder, int Width, int Kernel,
    int RowsPerPart, int Parts, int EndToken)
{
    private const string Table = "ple.ple_embedding.ngram_embedding";

    public bool SingleTable { get; init; }
    [JsonIgnore] public int Heads => checked((Order - 1) * HeadsPerOrder);
    [JsonIgnore] public int RowWidth => Width / Heads;
    [JsonIgnore] public int Rows => checked(RowsPerPart * Parts);
    [JsonIgnore] public int History => checked((Kernel - 1) * Order);

    public bool Applies(int layer) => Layers.AsSpan().Contains(layer);

    internal int CountIn(Planning.LayerRange layers)
    {
        int count = 0;
        foreach (int layer in Layers)
            if (layer >= layers.Start && layer < layers.End) ++count;
        return count;
    }

    public bool Equals(PerLayerEmbedding? other) => other != null && Order == other.Order &&
        HeadsPerOrder == other.HeadsPerOrder && Width == other.Width && Kernel == other.Kernel &&
        RowsPerPart == other.RowsPerPart && Parts == other.Parts && EndToken == other.EndToken &&
        SingleTable == other.SingleTable && Layers.AsSpan().SequenceEqual(other.Layers);

    public override int GetHashCode()
    {
        var digest = new HashCode();
        digest.Add(HashCode.Combine(Order, HeadsPerOrder, Width, Kernel, RowsPerPart, Parts, EndToken, SingleTable));
        foreach (int layer in Layers.AsSpan()) digest.Add(layer);
        return digest.ToHashCode();
    }

    public static bool IsTable(string name) =>
        name.Contains("." + Table + ".", StringComparison.Ordinal) && name.EndsWith(".weight", StringComparison.Ordinal);

    public string TableName(string prefix, int part) =>
        SingleTable ? prefix + Table : prefix + Table + ".shard_" + part.ToString(CultureInfo.InvariantCulture);

    internal void Validate(int layers, int vocab)
    {
        if (Layers is not { Length: > 0 } || Layers.Length > layers || Layers.Any(i => (uint)i >= (uint)layers) ||
            Layers.Distinct().Count() != Layers.Length || Order < 2 || HeadsPerOrder <= 0 ||
            Width <= 0 || Width % Heads != 0 || Kernel < 1 || Parts < 1 || RowsPerPart < 1 ||
            SingleTable && Parts != 1 || (uint)EndToken >= (uint)vocab || Rows < Heads)
            throw new InvalidDataException("Invalid layer embedding geometry.");
        _ = History;
    }

    internal static PerLayerEmbedding? Read(JsonElement text, string root, IReadOnlyDictionary<string, WeightSlice> map)
    {
        if (!text.TryGetProperty("ple_layer_ids", out var ids) || ids.ValueKind == JsonValueKind.Null ||
            ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() == 0)
        {
            if (map.Keys.Any(k => k.StartsWith(root, StringComparison.Ordinal) && IsTable(k)))
                throw new InvalidDataException("A layer embedding requires its list of layers.");
            return null;
        }
        if (ids.ValueKind != JsonValueKind.Array) throw new InvalidDataException(TensorProgram.Incomplete);
        if (ids.GetArrayLength() > map.Count) throw new InvalidDataException(TensorProgram.Incomplete);
        // The configuration uses ordinal layer numbers. Weight names use zero-based indices.
        var layers = ids.EnumerateArray().Select(i => checked(i.GetInt32() - 1)).ToArray();
        string Prefix(int layer) => root + "layers." + layer.ToString(CultureInfo.InvariantCulture) + ".";
        string first = Prefix(layers[0]) + Table;
        bool single = map.ContainsKey(first + ".weight");
        int parts = 1;
        if (!single && (!text.TryGetProperty("split_ngram_parts", out var count) ||
            count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out parts)))
            throw new InvalidDataException("A partitioned n-gram table requires a partition count.");
        if (parts < 1 || parts > map.Count / layers.Length ||
            !map.TryGetValue(first + (single ? ".weight" : ".shard_0.weight"), out var table) ||
            table.Dimensions is not [> 0 and <= int.MaxValue, > 0])
            throw new InvalidDataException("Invalid or missing n-gram partitions.");
        int Read(string key) => text.GetProperty(key).GetInt32();
        var end = text.GetProperty("eos_token_id");
        int endToken = end.ValueKind == JsonValueKind.Array && end.GetArrayLength() > 0 ? end[0].GetInt32() : end.GetInt32();
        var result = new PerLayerEmbedding(layers, Read("ngram_size"), Read("heads_per_ngram"),
            Read("ple_embed_dim"), Read("ple_conv_kernel_size"), (int)table.Dimensions[0], parts, endToken)
            { SingleTable = single };
        result.Validate(Read("num_hidden_layers"), Read("vocab_size"));
        int hidden = Read("hidden_size"), streams = Read("hc_count");
        foreach (int index in layers)
        {
            string prefix = Prefix(index);
            var expected = WeightLayout.PerLayerIndex(result, prefix)
                .Concat(WeightLayout.PerLayer(result, prefix, hidden, streams));
            foreach (var shape in expected)
            {
                if (!map.TryGetValue(shape.Name, out var item)) throw new InvalidDataException(TensorProgram.Incomplete);
                item.Validate(shape);
            }
        }
        int physical = map.Keys.Count(k => k.StartsWith(root, StringComparison.Ordinal) && IsTable(k));
        if (physical != parts * layers.Length) throw new InvalidDataException("Unexpected n-gram partition.");
        return result;
    }
}
