using System.Runtime.InteropServices;
using static TorchSharp.torch;

/// <summary>Compare activation streams without allocating a dense difference tensor.</summary>
internal sealed class ActivationError
{
    private long _entries, _changed;
    private double _squared;
    private float _maximum, _referenceMagnitude;

    internal void Add(Tensor expected, Tensor actual)
    {
        if (expected.dtype != ScalarType.Float32 || actual.dtype != ScalarType.Float32 ||
            !actual.shape.AsSpan().SequenceEqual(expected.shape))
            throw new InvalidDataException("Activation shapes or types differ.");
        Add(MemoryMarshal.Cast<byte, float>(expected.bytes), MemoryMarshal.Cast<byte, float>(actual.bytes));
    }

    internal void Add(ReadOnlySpan<float> expected, ReadOnlySpan<float> actual)
    {
        if (expected.Length != actual.Length) throw new InvalidDataException("Activation lengths differ.");
        _entries = checked(_entries + expected.Length);
        for (int i = 0; i < expected.Length; ++i)
        {
            float delta = Math.Abs(expected[i] - actual[i]);
            if (delta != 0) ++_changed;
            if (!float.IsFinite(delta)) throw new InvalidDataException("A non-finite difference was observed.");
            if (delta > _maximum)
            {
                _maximum = delta;
                _referenceMagnitude = Math.Abs(expected[i]);
            }
            _squared += (double)delta * delta;
        }
    }

    internal void Verify(float tolerance)
    {
        if (_entries == 0) throw new InvalidDataException("No activation values.");
        Console.WriteLine($"Changed {_changed}/{_entries} values, max {_maximum:E4} at magnitude {_referenceMagnitude:E4}, " +
            $"RMS {Math.Sqrt(_squared / _entries):E4}.");
        if (!float.IsFinite(tolerance) || tolerance < 0 || _maximum > tolerance)
            throw new InvalidDataException("Activation replay exceeded precision bound.");
    }
}
