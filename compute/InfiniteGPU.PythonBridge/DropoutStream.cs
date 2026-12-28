using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

/// <summary>One virtual Philox stream per interpreter. Its offset is independent of CPU draws.
/// The interpreter lock serializes reservations and commits, including explicit seed resets.</summary>
internal sealed class DropoutStream
{
    private ulong _seed;
    private ulong _offset;
    private long _version;

    internal void Reset(ulong seed)
    {
        _seed = seed;
        _offset = 0;
        ++_version;
    }

    internal DropoutStream Snapshot(Frame f, nint generator)
    {
        ulong seed = PyLong_AsUnsignedLongLong(f.Invoke(generator, "initial_seed"));
        if (PyErr_Occurred() != 0) throw Frame.Failed();
        if (seed != _seed) Reset(seed);
        return (DropoutStream)MemberwiseClone();
    }

    internal void Fill(float keep, Span<byte> mask, CancellationToken token)
        => _offset = PhiloxDropout.Fill(_seed, _offset, keep, mask, token);

    internal void Commit(DropoutStream trial)
    {
        if (trial._version != _version || trial._seed != _seed || trial._offset <= _offset)
            throw new InvalidDataException("Concurrent modification of the dropout stream.");
        _offset = trial._offset;
        ++_version;
    }
}
