using System.Text;
using static InfiniteGPU.Compute.Models.FlaxMessagePack;

namespace InfiniteGPU.Compute.Models;

/// <summary>Flatten maps iteratively and join Flax's ordered chunks without allocating the underlying arrays.</summary>
internal sealed class FlaxDirectory(string file, long bytes, int maxMetadata)
{
    private const string Marker = ".__msgpack_chunked_array__";
    private readonly Dictionary<string, WeightSlice> _arrays = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _numbers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _chunked = new(StringComparer.Ordinal);

    internal async Task<WeightSlice[]> ReadAsync(FlaxMessagePack input, ISet<string>? expected = null)
    {
        var path = new StringBuilder();
        var maps = new Stack<(int Length, int Count)>();
        maps.Push((0, await input.MapAsync(await input.TokenAsync())));
        long logical = 0;
        while (maps.TryPop(out var map))
        {
            if (map.Count == 0) continue;
            path.Length = map.Length;
            if (map.Count > 1) maps.Push((map.Length, map.Count - 1));
            string key = (await input.KeyAsync()).Replace('/', '.');
            if (key.StartsWith('.') || key.EndsWith('.') || key.Contains("..", StringComparison.Ordinal) ||
                key.Any(char.IsControl)) throw Invalid();
            if (path.Length > 0) path.Append('.');
            path.Append(key);
            byte token = await input.TokenAsync();
            if (token is >= 0x80 and < 0x90 or 0xde or 0xdf)
            {
                maps.Push((path.Length, await input.MapAsync(token)));
                continue;
            }
            logical = checked(logical + path.Length);
            if (logical > maxMetadata) throw Invalid();
            string name = path.ToString();
            if (token == 0xc3 && name.EndsWith(Marker, StringComparison.Ordinal))
            {
                if (!_chunked.Add(name[..^Marker.Length])) throw Invalid();
            }
            else if (token < 0x80 || token is >= 0xcc and <= 0xcf)
            {
                if (!_numbers.TryAdd(name, await input.DimensionAsync(token))) throw Invalid();
            }
            else if (!_arrays.TryAdd(name, await input.ArrayAsync(token, file, name))) throw Invalid();
        }
        if (input.Position != bytes) throw Invalid();
        foreach (string name in _chunked) Join(name);
        if (_numbers.Count != 0 || _arrays.Count == 0 || expected != null && !expected.SetEquals(_arrays.Keys))
            throw Invalid();

        var result = new WeightSlice[_arrays.Count];
        var names = new HashSet<string>(StringComparer.Ordinal);
        long end = -1;
        int index = 0;
        foreach (var item in _arrays.Values.OrderBy(t => t.Offset))
        {
            int chunk = item.Name.LastIndexOf(".chunks.", StringComparison.Ordinal);
            if (chunk > 0 && _chunked.Contains(item.Name[..chunk])) throw Invalid();
            var tensor = Bind(item, end);
            if (tensor.Offset < end || !names.Add(tensor.Name)) throw Invalid();
            TensorSource.Validate(tensor, bytes);
            result[index++] = tensor;
            end = TensorSource.End(tensor);
        }
        return result;
    }

    private void Join(string name)
    {
        var shape = new List<long>();
        while (_numbers.Remove(FormattableString.Invariant($"{name}.shape.{shape.Count}"), out long axis))
        {
            if (shape.Count == 16 || axis <= 0) throw Invalid();
            shape.Add(axis);
        }
        var chunks = new List<TensorPart>();
        string? dtype = null;
        while (_arrays.Remove(FormattableString.Invariant($"{name}.chunks.{chunks.Count}"), out var chunk))
        {
            dtype ??= chunk.DType;
            if (chunk.Dimensions.Length != 1 || chunk.DType != dtype) throw Invalid();
            chunks.Add(new(chunk.Offset, chunk.Length));
        }
        if (dtype == null || shape.Count == 0) throw Invalid();
        long[] dimensions = shape.ToArray();
        var array = new WeightSlice(name, file, chunks[0].Start, TensorSource.ByteLength(dtype, dimensions), dtype, dimensions)
        {
            SourceLayout = new(false, chunks.ToArray(), -1)
        };
        if (!_arrays.TryAdd(name, array)) throw Invalid();
    }

    private static WeightSlice Bind(WeightSlice tensor, long previous)
    {
        string name = tensor.Name;
        if (name.StartsWith("params.", StringComparison.Ordinal)) name = name["params.".Length..];
        bool running = name.StartsWith("batch_stats.", StringComparison.Ordinal);
        if (running) name = name["batch_stats.".Length..];
        int split = name.LastIndexOf('.') + 1;
        string role = name[split..];
        string suffix = role switch
        {
            "kernel" or "embedding" or "scale" => "weight",
            "mean" when running => "running_mean",
            "var" when running => "running_var",
            _ => role
        };
        bool kernel = role == "kernel" && tensor.Dimensions.Length >= 2;
        return TensorSource.Bind(tensor, name[..split] + suffix, kernel, previous);
    }
}
