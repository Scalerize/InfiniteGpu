using System;
using InfiniteGPU.Desktop.Services.Inference;
using System.IO;
using System.Linq;
using System.Threading;
using Google.Protobuf;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed partial class OnnxWeights
{
    internal TensorProto Band(OnnxWeights original, TensorProto source, string name, int axis, int first, int count)
    {
        var dims = source.Dims.ToArray();
        if ((uint)axis >= (uint)dims.Length || first < 0 || count < 1 || first > dims[axis] - count ||
            !new TensorLayout(source.DataType, dims).CanTransfer)
            throw new InvalidDataException("Invalid ONNX initializer subdivision.");
        long unit = TensorLayout.Bytes(source.DataType, TensorLayout.Elements(dims[(axis + 1)..]));
        long stride = checked(unit * dims[axis]);
        dims[axis] = count;
        var header = new TensorProto { Name = name, DataType = source.DataType, Dims = { dims } };
        WeightSlice? external = null;
        if (source.DataLocation == TensorProto.Types.DataLocation.External)
            external = original._slices[source.Name];
        _bands.Add(name, new WeightBand(header, source, external, first * unit, stride, count * unit));
        return header;
    }

    // One dense row-major interval per outer index. A cut on the leading axis
    // collapses to a single read, including for a multi-gigabyte external tensor.
    private sealed record WeightBand(TensorProto Header, TensorProto Source, WeightSlice? External,
        long Start, long Stride, long Run)
    {
        internal TensorProto Load(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var value = Header.Clone();
            long length = TensorLayout.Bytes(value.DataType, TensorLayout.Elements(value.Dims));
            if (length <= 0 || length > Array.MaxLength || Run <= 0 || length % Run != 0)
                throw new InvalidDataException("Invalid ONNX weight band length.");
            int run = (int)Run;
            if (External is { Stream: null }) return External.Reference(value, Start, Stride, Run, length);
            if (Source.RawData.Length != 0 && length == run)
            {
                value.RawData = UnsafeByteOperations.UnsafeWrap(Source.RawData.Memory.Slice(checked((int)Start), run));
                return value;
            }

            var buffer = GC.AllocateUninitializedArray<byte>((int)length);
            if (External != null)
                External.Read(buffer, Start, Stride, run, token);
            else
            {
                long offset = Start;
                for (int i = 0; i < buffer.Length; i += run, offset += Stride)
                {
                    if ((i / run & 255) == 0) token.ThrowIfCancellationRequested();
                    var target = buffer.AsSpan(i, run);
                    if (Source.RawData.Length != 0)
                        Source.RawData.Span.Slice(checked((int)offset), run).CopyTo(target);
                    else
                        DenseTensorData.CopyTyped(Source, offset, target, token);
                }
            }
            value.RawData = UnsafeByteOperations.UnsafeWrap(buffer);
            return value;
        }

    }
}
