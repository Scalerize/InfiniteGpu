using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.Formats.PyTorch;

/// <summary>A bounded, invocation-local file namespace. Reads of immutable attachments
/// are private copies. Only this invocation can read its newly saved tensors.
/// No name is interpreted as a filesystem path or URL.</summary>
public sealed class TensorFiles
{
    private readonly Dictionary<string, ReadOnlyMemory<byte>> _inputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _outputs = new(StringComparer.Ordinal);
    private int _remaining;

    public TensorFiles(int maximumBytes = 32 << 20)
    {
        if (maximumBytes is <= 0 or > 32 << 20) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        _remaining = maximumBytes;
    }

    public void AddInput(string name, ReadOnlySpan<byte> data)
    {
        CheckName(name);
        if (data.IsEmpty || data.Length > _remaining || _inputs.Count + _outputs.Count >= 128 ||
            _inputs.ContainsKey(name) || _outputs.ContainsKey(name)) throw Invalid();
        _inputs.Add(name, data.ToArray());
        _remaining -= data.Length;
    }

    public byte[] Read(string name, ScalarType type, int elements, CancellationToken token = default)
    {
        var bytes = Slice(name, type, elements);
        token.ThrowIfCancellationRequested();
        return bytes.ToArray();
    }

    public void ReadInto(string name, ScalarType type, int elements, Span<byte> destination,
        CancellationToken token = default)
    {
        var bytes = Slice(name, type, elements);
        if (destination.Length != bytes.Length) throw Invalid();
        token.ThrowIfCancellationRequested();
        bytes.CopyTo(destination);
    }

    public void Save(string name, TensorSpec spec, ReadOnlySpan<byte> data, CancellationToken token = default)
    {
        CheckName(name);
        if (spec.IsAffineQuantized || spec.VariableAxis.HasValue || spec.Bytes != data.Length ||
            _inputs.ContainsKey(name)) throw Invalid();
        int previous = _outputs.GetValueOrDefault(name)?.Length ?? 0;
        if (previous == 0 && _inputs.Count + _outputs.Count >= 128) throw Invalid();
        int available = _remaining + previous;
        byte[] archive = TorchTensorArchive.Write(spec.Type, spec.Dimensions.AsSpan(), data, available, token);
        token.ThrowIfCancellationRequested();
        _outputs[name] = archive;
        _remaining = available - archive.Length;
    }

    public byte[] Saved(string name) =>
        _outputs.TryGetValue(name, out var output) ? output.ToArray() : throw Invalid();

    private ReadOnlySpan<byte> Slice(string name, ScalarType type, int elements)
    {
        CheckName(name);
        if (!BitConverter.IsLittleEndian || elements <= 0) throw Invalid();
        if (!_inputs.TryGetValue(name, out var file))
        {
            if (!_outputs.TryGetValue(name, out var saved)) throw Invalid();
            file = saved;
        }
        var spec = new TensorSpec(type, [elements]);
        if (spec.Bytes > file.Length) throw Invalid();
        var bytes = file.Span[..(int)spec.Bytes];
        if (type == ScalarType.Bool && bytes.ContainsAnyExcept((byte)0, (byte)1)) throw Invalid();
        return bytes;
    }

    private static void CheckName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 104 || name[0] == '.' || name[^1] == '.' ||
            name.Contains("..", StringComparison.Ordinal) ||
            name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-' or '.'))) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Invalid or unavailable model attachment.");
}
