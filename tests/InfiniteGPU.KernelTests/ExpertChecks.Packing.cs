using System.Text.Json;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.KernelTests;

internal static partial class ExpertChecks
{
    private sealed class Slices(Dictionary<string, WeightSlice> slices) : IWeights
    {
        public WeightSlice Resolve(string name) => slices[name];
    }

    private static (DecoderConfig Config, IWeights Weights) Repack(DecoderConfig config, string directory,
        SafeTensorArchive archive, string path, ExpertPacking packing)
    {
        var mapped = archive.Tensors.Where(t => !t.Name.Contains(".experts.", StringComparison.Ordinal))
            .ToDictionary(t => t.Name);
        var source = config.Experts!;
        var target = source with { Packing = packing, WeightSuffix = packing != ExpertPacking.FusedGateUp };
        using var output = File.Create(path);
        for (int layer = 0; layer < config.NumHiddenLayers; ++layer)
        {
            if (!source.Routed(layer)) continue;
            string prefix = source.Prefix(layer);
            var keys = target.Keys(prefix, 0);
            Write(keys.Gate, k => k.Gate, keys.Up == null);
            if (keys.Up != null) Write(keys.Up, k => k.Up!);
            Write(keys.Down, k => k.Down);

            void Write(string key, Func<ExpertKeys, string> select, bool fused = false)
            {
                long start = output.Position;
                var first = archive.Resolve(select(source.Keys(prefix, 0)));
                for (int expert = 0; expert < source.Count; ++expert)
                {
                    var roles = source.Keys(prefix, expert);
                    Append(archive.Resolve(select(roles)));
                    if (fused) Append(archive.Resolve(roles.Up!));
                }
                long rows = first.Dimensions[0] * (fused ? 2 : 1);
                mapped.Add(key, new(key, path, start, output.Position - start, first.DType,
                    [source.Count, rows, first.Dimensions[1]]));
            }
        }
        var original = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(Path.Combine(directory, "config.json")));
        var binding = TensorSchema.Bind(original, mapped.Values);
        var packed = DecoderConfig.Parse(binding.ResolvedConfig!);
        if (packed.Experts != target) throw new InvalidDataException("Incorrect packed expert geometry.");
        return (packed, new Slices(mapped));

        void Append(WeightSlice slice)
        {
            using var file = File.OpenRead(slice.File);
            file.Position = slice.Offset;
            var bytes = new byte[checked((int)slice.Length)];
            file.ReadExactly(bytes);
            output.Write(bytes);
        }
    }
}
