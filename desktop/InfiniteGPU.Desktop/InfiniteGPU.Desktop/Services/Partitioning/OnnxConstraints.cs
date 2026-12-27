using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using InfiniteGPU.Compute.Operators;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static class OnnxConstraints
{
    internal const string Key = "infinitegpu.dimensions.v2";
    internal const string RelationsKey = "infinitegpu.relations.v1";
    private static readonly JsonSerializerOptions Protocol = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, AllowDuplicateProperties = false, MaxDepth = 8
    };

    internal static void Attach(ModelProto model, CaptureManifest manifest, bool alreadyBound = false)
    {
        Bind(Key, manifest.Dimensions.Count == 0 ? null : manifest.Dimensions);
        Bind(RelationsKey, manifest.Relations);

        void Bind<T>(string key, Dictionary<string, T>? limits)
        {
            var entries = model.MetadataProps.Where(p => p.Key == key).Take(2).ToArray();
            if (limits == null)
            {
                if (entries.Length != 0) throw Invalid();
                return;
            }
            var value = JsonSerializer.Serialize(limits, Protocol);
            if (value.Length > 1 << 20) throw Invalid();
            if (alreadyBound)
            {
                if (entries is not [var item] || item.Value != value) throw Invalid();
                return;
            }
            if (entries.Length != 0) throw Invalid();
            model.MetadataProps.Add(new StringStringEntryProto { Key = key, Value = value });
        }
    }

    internal static void CheckDimensions(ModelProto model, Dictionary<string, long> symbols)
    {
        Dictionary<string, DimensionRange>? limits = null;
        Dictionary<string, DimensionRelation>? relations = null;
        foreach (var item in model.MetadataProps)
        {
            if (item.Key == Key) limits = Read(item, limits);
            if (item.Key == RelationsKey) relations = Read(item, relations);
        }
        if (limits != null)
            foreach (var (name, range) in limits)
            {
                if (range == null) throw Invalid();
                range.Validate();
                if (symbols.TryGetValue(name, out long size)) range.Bind(size);
            }
        DimensionRelation.Bind(relations, limits, symbols);
    }

    private static Dictionary<string, T> Read<T>(StringStringEntryProto item, Dictionary<string, T>? previous)
    {
        if (previous != null || item.Value.Length > 1 << 20) throw Invalid();
        try { return JsonSerializer.Deserialize<Dictionary<string, T>>(item.Value, Protocol) ?? throw Invalid(); }
        catch (JsonException) { throw Invalid(); }
    }

    private static InvalidDataException Invalid() => new("Invalid or ambiguous graph constraints.");
}
