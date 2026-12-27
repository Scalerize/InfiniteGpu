using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Compute.Hub;

/// <summary>Bind the public amafloat-torch flat matrix directory. Only the
/// validated views are retained. External metadata never becomes executable.</summary>
internal sealed class AmaDirectory
{
    internal const string Prefix = "amaf::";
    private readonly Dictionary<string, AmaLayout> _projections = new(StringComparer.Ordinal);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Matrix(int[] Shape, long[] Stride, long N, long Rows, int Slices, long[] Offsets,
        string Src, string[] Tied, JsonElement? Grid);

    internal static AmaDirectory Read(string raw, Dictionary<string, WeightSlice> source)
    {
        if (raw.Length is < 2 or > 4 << 20) throw AmaLayout.Invalid();
        using var description = JsonDocument.Parse(raw, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (description.RootElement.ValueKind != JsonValueKind.Object) throw AmaLayout.Invalid();
        var directory = new AmaDirectory();
        foreach (var item in description.RootElement.EnumerateObject())
        {
            if (directory._projections.Count >= 4096 || !ProjectionMapping.Layer(item.Name) ||
                !source.Remove(Prefix + item.Name, out var physical) || physical.DType != "U8" ||
                physical.Dimensions is not [var bytes] || bytes != physical.Length || physical.Ggml.HasValue)
                throw AmaLayout.Invalid();
            var spec = ComponentCheckpoint.Read<Matrix>(item.Value);
            if (spec.Src is not ("bf16" or "f16") || spec.Grid != null || spec.Tied is not [] ||
                spec.Shape is not [> 0, > 0] || spec.Stride is not [var stride, 1] || stride != spec.Shape[1])
                throw new NotSupportedException("Expected a contiguous untied 16-bit lossless matrix.");
            var layout = new AmaLayout(spec.Shape[0], spec.Shape[1], spec.Slices, spec.Src == "f16");
            layout.Validate(bytes);
            if (spec.N != layout.Count || spec.Rows != layout.Padded / 256 ||
                spec.Offsets is not [0, AmaLayout.LookupBytes, var start, var low] ||
                start != layout.StreamOffset || low != bytes - layout.Padded)
                throw AmaLayout.Invalid();

            // This logical descriptor is for architecture matching only.
            // ReadHeadersAsync retains the original byte offsets and sizes.
            string key = item.Name + ".weight";
            if (!directory._projections.TryAdd(key, layout) || !source.TryAdd(key,
                new(key, "", 0, checked(2 * layout.Count), layout.Half ? "F16" : "BF16", [layout.Rows, layout.Columns])))
                throw AmaLayout.Invalid();
        }
        if (directory._projections.Count == 0 || source.Keys.Any(k => k.StartsWith(Prefix, StringComparison.Ordinal)))
            throw AmaLayout.Invalid();
        return directory;
    }

    internal ComponentState State(Func<string, string> canonical)
    {
        var layouts = _projections.ToDictionary(p => canonical(p.Key), p => p.Value, StringComparer.Ordinal);
        return new("", key => canonical(key.StartsWith(Prefix, StringComparison.Ordinal)
            ? key[Prefix.Length..] + ".weight" : key),
            Split: (name, bytes) => layouts.GetValueOrDefault(name)?.Split(name, bytes));
    }
}
