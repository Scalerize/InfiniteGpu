using System.Text.Json;
using System.Text.Json.Nodes;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

/// <summary>Bind the logical projections before recognizing the operations. Physical offsets and
/// companion tensors are used exclusively for staging the assigned weights.</summary>
internal static class GroupedCheckpoint
{
    internal static bool IsPacked(WeightSlice tensor) => tensor.Name.EndsWith(".qweight", StringComparison.Ordinal) ||
        BlockMatrixIndex.PackedRow(tensor);

    internal static bool HasPacked(JsonElement description, IReadOnlyCollection<WeightSlice> tensors) =>
        tensors.Any(IsPacked) || ByteCheckpoint.Described(description) && tensors.Any(ByteCheckpoint.IsWeight);

    internal static CheckpointBinding Bind(JsonElement description, Dictionary<string, WeightSlice> source,
        JsonElement? audioCodec)
    {
        var logical = new Dictionary<string, WeightSlice>(source, StringComparer.Ordinal);
        var formats = new Dictionary<string, GroupedPacking>(StringComparer.Ordinal);
        var bytes = ByteCheckpoint.Open(description, source);
        foreach (var item in source.Values)
        {
            bool scaled = bytes != null && ByteCheckpoint.IsWeight(item);
            if (!scaled && !IsPacked(item)) continue;
            var (shape, format) = scaled ? bytes!.Bind(item) : Projection(description, item, source);
            var physical = format.Physical(shape);
            item.Validate(physical);
            logical.Remove(item.Name);
            foreach (var parameter in format.Parameters(physical))
            {
                if (!logical.Remove(parameter.Name, out var companion)) throw new InvalidDataException(TensorProgram.Incomplete);
                companion.Validate(parameter);
            }
            if (!logical.TryAdd(shape.Name, new(shape.Name, string.Empty, 0,
                    shape.StorageBytes(4), format.LogicalType, shape.Dimensions)))
                throw new InvalidDataException("A projection cannot have both packed and dense storage.");
            formats.Add(shape.Name, format);
        }
        if (bytes != null && logical.Keys.Any(ByteCheckpoint.ExtraCalibration))
            throw new InvalidDataException("A quantization scale has no matching projection.");

        var schema = TensorSchema.Bind(description, logical.Values, audioCodec);
        var rows = schema.Network.Family == PipelineFamily.Causal ? null :
            GroupedRows.Create(formats.Where(p => !p.Value.Channels)
                .ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
        if (rows != null) schema = schema with { Network = schema.Network with { PackedRows = rows } };
        if (schema.Network.Hybrid is { } route)
        {
            var decoder = (schema.Decoder ?? throw new InvalidDataException(TensorProgram.Incomplete))
                .WithGroupedStorage(logical, formats);
            var model = route.Model with { Text = decoder.Hybrid! };
            return schema.WithHybrid(route with { Model = model }) with { Decoder = decoder };
        }
        if (schema.Decoder == null && !DecoderConfig.Supports(schema.Program.Implementation))
        {
            if (rows == null || formats.Values.Any(p => p.Channels) || schema.Network.Gated != null ||
                formats.Keys.Any(k => logical[k].Dimensions.Length != 2))
                throw new NotSupportedException("This operator does not support this packed projection layout.");
            return schema;
        }
        var config = schema.Decoder ?? DecoderConfig.Parse(schema.ResolvedConfig ??
            JsonSerializer.SerializeToUtf8Bytes(description));
        var result = config.WithGroupedStorage(logical, formats);
        if (schema.Network.PatchPrompt != null || schema.Network.GridPrompt != null)
        {
            var resolved = JsonNode.Parse(schema.ResolvedConfig!)!.AsObject();
            resolved["text_config"] = JsonSerializer.SerializeToNode(result, HybridModel.Options);
            return schema with { Decoder = result, ResolvedConfig = JsonSerializer.SerializeToUtf8Bytes(resolved) };
        }
        return schema with { Decoder = result };
    }

    private static (TensorShape, GroupedPacking) Projection(JsonElement description, WeightSlice item,
        Dictionary<string, WeightSlice> source)
    {
        if (BlockMatrixIndex.PackedRow(item))
            return GroupedPacking.ReadRows(description, item, source);
        if (!description.TryGetProperty("quantization_config", out var settings) || settings.ValueKind != JsonValueKind.Object)
            throw new NotSupportedException("Packed projections require a quantization description.");
        var format = GroupedPacking.ReadChannels(settings, item, source);
        var (rows, columns) = format.LogicalDimensions(new(item.Name, item.Dimensions));
        string name = format.LogicalName(item.Name);
        return (new TensorShape(name, [rows, columns]) { StorageType = format.ScaleType }, format);
    }
}
