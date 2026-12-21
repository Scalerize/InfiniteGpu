using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using Microsoft.Win32.SafeHandles;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Frozen tensor slices. A disk-only lookup table is never promoted into a full embedding matrix.</summary>
internal sealed class StageWeights : IDisposable
{
    private readonly Dictionary<string, Tensor> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Path, ScalarType Type), Tensor> _maps = [];
    private readonly Device _device;
    private readonly ScalarType _target;
    private readonly WeightSlice? _rows;
    private readonly SafeFileHandle? _input;
    public Tensor this[string name] => _values[name];

    public StageWeights(IWeights source, StageDefinition definition, Device device, CancellationToken ct)
    {
        _device = device;
        _target = definition.Workload.WeightBytes == 4 ? ScalarType.Float32 : ScalarType.BFloat16;
        try
        {
            foreach (var expected in WeightLayout.ForStage(definition.Config.Shape, definition.Layers,
                         definition.Workload.ReturnToEmbedding))
            {
                ct.ThrowIfCancellationRequested();
                var slice = source.Resolve(expected.Name);
                slice.Validate(expected);
                if (expected.Name == WeightLayout.Embedding && definition.First &&
                    (!definition.Config.TieWordEmbeddings || !definition.Projects))
                {
                    _rows = slice;
                    _input = File.OpenHandle(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
                    continue;
                }
                using var scope = NewDisposeScope();
                var dtype = TypeOf(slice);
                if (device.type == DeviceType.CPU && _target == dtype && TryMap(slice, expected, dtype)) continue;
                var flat = empty(expected.Elements, _target, device: device);
                using var handle = File.OpenHandle(slice.File, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
                var elementBytes = slice.Length / expected.Elements;
                long tile = Math.Min(expected.Elements, PipelinePlanner.ConversionBufferBytes / elementBytes);
                // At most one input tile while widening F16/BF16, even for the vocabulary.
                // Copy directly into CPU weights when no conversion is needed.
                using var buffer = device.type == DeviceType.CPU && _target == dtype
                    ? null : empty(tile, dtype, device: CPU);
                for (long offset = 0; offset < expected.Elements;)
                {
                    ct.ThrowIfCancellationRequested();
                    var size = Math.Min(tile, expected.Elements - offset);
                    using var part = flat.narrow(0, offset, size);
                    using var input = buffer?.narrow(0, 0, size);
                    ReadExactly(handle, (input ?? part).bytes, checked(slice.Offset + offset * elementBytes));
                    if (input is not null) part.copy_(input);
                    offset += size;
                }
                var value = flat.view(expected.Dimensions);
                _values.Add(expected.Name, value.DetachFromDisposeScope());
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static ScalarType TypeOf(WeightSlice slice) => slice.DType switch
    {
        "F16" => ScalarType.Float16,
        "BF16" => ScalarType.BFloat16,
        "F32" => ScalarType.Float32,
        _ => throw new NotSupportedException("Unsupported model tensor type.")
    };

    // Native-precision CPU tensors use private file mappings. Model data cannot be modified by the optimizer.
    // Local multi-tensor shards share one mapping. Providers store one file per digest.
    private bool TryMap(WeightSlice slice, TensorShape expected, ScalarType type)
    {
        long elementSize = slice.Length / expected.Elements;
        if (slice.Offset < 0 || slice.Offset % elementSize != 0 || slice.Length < 64 * 1024) return false;
        var key = (slice.File, type);
        if (!_maps.TryGetValue(key, out var file))
        {
            long bytes = new FileInfo(slice.File).Length;
            if (slice.Offset > bytes - slice.Length) throw new EndOfStreamException("Truncated model tensor.");
            try
            {
                file = from_file(slice.File, shared: false, size: bytes / elementSize, dtype: type, device: CPU);
                _maps.Add(key, file.DetachFromDisposeScope());
            }
            catch (Exception e) when (e is NotSupportedException or EntryPointNotFoundException or
                System.Runtime.InteropServices.ExternalException or IOException) { return false; }
        }
        var value = file.narrow(0, slice.Offset / elementSize, expected.Elements).view(expected.Dimensions);
        _values.Add(expected.Name, value.DetachFromDisposeScope());
        return true;
    }

    internal Tensor? InputRows(int[] tokens)
    {
        if (_input == null || _rows == null) return null;
        int width = checked((int)_rows.Dimensions[1]);
        int rowBytes = checked(width * (_rows.DType == "F32" ? 4 : 2));
        var result = empty(tokens.Length, width, TypeOf(_rows), device: CPU);
        var bytes = result.bytes;
        for (int i = 0; i < tokens.Length; i++)
        {
            if ((uint)tokens[i] >= (ulong)_rows.Dimensions[0]) throw new InvalidDataException("Invalid embedding row.");
            ReadExactly(_input, bytes.Slice(checked(i * rowBytes), rowBytes), checked(_rows.Offset + (long)tokens[i] * rowBytes));
        }
        return result.to(_target, _device);
    }

    private static void ReadExactly(SafeFileHandle file, Span<byte> destination, long position)
    {
        while (!destination.IsEmpty)
        {
            int read = RandomAccess.Read(file, destination, position);
            if (read == 0) throw new EndOfStreamException("Truncated model tensor.");
            destination = destination[read..];
            position += read;
        }
    }

    internal int MappingCount => _maps.Count;

    public void Dispose()
    {
        foreach (var tensor in _values.Values) tensor.Dispose();
        _values.Clear();
        foreach (var file in _maps.Values) file.Dispose();
        _maps.Clear();
        _input?.Dispose();
    }
}
