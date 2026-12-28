using System;
using System.IO;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

internal sealed class LimitedBuffer(int maximum) : MemoryStream
{
    public override void Write(byte[] buffer, int offset, int count)
    {
        EnsureFits(count);
        base.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        EnsureFits(buffer.Length);
        base.Write(buffer);
    }

    public override void WriteByte(byte value)
    {
        EnsureFits(1);
        base.WriteByte(value);
    }

    private void EnsureFits(int count)
    {
        if (count < 0 || count > maximum - Position) throw TensorCodec.Oversize();
        if (Position + count > Capacity && Capacity > maximum / 2) Capacity = maximum;
    }
}
