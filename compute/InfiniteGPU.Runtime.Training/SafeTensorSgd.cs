using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Runtime.Training;

/// <summary>One all-or-nothing update on a private copy. Nothing is published until all ports validate.</summary>
public sealed class SafeTensorSgd
{
    public const int MaximumStateBytes = 32 << 20;
    private byte[]? _state;
    private readonly IReadOnlyDictionary<string, WeightSlice> _index;
    private readonly HashSet<string> _updated = new(StringComparer.Ordinal);
    private readonly float _rate;

    public SafeTensorSgd(ReadOnlySpan<byte> state, float learningRate)
    {
        if (!(learningRate is >= 1e-10f and <= 1f) || state.Length > MaximumStateBytes)
            throw Invalid();
        _rate = learningRate;
        _state = state.ToArray();
        _index = SafeTensorReader.IndexBuffer(_state);
        if (_index.Count is < 1 or > 1024) throw Invalid();
        foreach (var slice in _index.Values)
        {
            long size = slice.DType switch { "F32" => 4, "BOOL" => 1, _ => throw Invalid() };
            if (slice.Dimensions.Length > 8 || slice.Ggml.HasValue) throw Invalid();
            foreach (long axis in slice.Dimensions)
            {
                if (axis < 1 || axis > _state.Length / size) throw Invalid();
                size *= axis;
            }
            if (size != slice.Length) throw Invalid();
            var span = _state.AsSpan((int)slice.Offset, (int)size);
            if (slice.DType == "BOOL")
            {
                if (span.ContainsAnyExcept((byte)0, (byte)1)) throw Invalid();
            }
            else foreach (float value in MemoryMarshal.Cast<byte, float>(span))
                if (!float.IsFinite(value)) throw Invalid();
        }
    }

    public void Update(string name, long[] shape, ReadOnlySpan<byte> gradient, CancellationToken ct)
    {
        // Return ownership only after the entire tensor succeeds. Any failure, including
        // cancellation halfway through a tensor, permanently discards this private copy.
        var state = TakeState();
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(name) || shape == null || !_index.TryGetValue(name, out var slot) || slot.DType != "F32" ||
            !shape.AsSpan().SequenceEqual(slot.Dimensions) || gradient.Length != slot.Length || !_updated.Add(name))
            throw Invalid();
        var values = MemoryMarshal.Cast<byte, float>(state.AsSpan((int)slot.Offset, gradient.Length));
        var delta = MemoryMarshal.Cast<byte, float>(gradient);
        if (!SgdKernel.TryApply(values, delta, _rate, ct)) throw Invalid();
        Volatile.Write(ref _state, state);
    }

    public byte[] Finish()
    {
        var state = TakeState();
        return _updated.Count == 0 ? throw Invalid() : state;
    }

    private byte[] TakeState() => Interlocked.Exchange(ref _state, null) ?? throw Invalid();
    private static InvalidDataException Invalid() => new("Invalid state or gradient for the training step.");
}
