using System;
using System.Buffers.Binary;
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
                        CopyTyped(Source, offset, target, token);
                }
            }
            value.RawData = UnsafeByteOperations.UnsafeWrap(buffer);
            return value;
        }

        // Normalize protobuf's packed numeric fields to fixed-width raw_data.
        // The serialized size stays predictable without scanning values at planning time.
        private static void CopyTyped(TensorProto source, long offset, Span<byte> destination, CancellationToken token)
        {
            int size = (int)TensorLayout.Bytes(source.DataType, 1);
            int index = checked((int)(offset / size));
            for (; !destination.IsEmpty; destination = destination[size..], index++)
            {
                if ((index & 16383) == 0) token.ThrowIfCancellationRequested();
                switch (source.DataType)
                {
                    case 1: BinaryPrimitives.WriteSingleLittleEndian(destination, source.FloatData[index]); break;
                    case 2 or 3 or 9: destination[0] = unchecked((byte)source.Int32Data[index]); break;
                    case 4 or 5 or 10 or 16:
                        BinaryPrimitives.WriteUInt16LittleEndian(destination, unchecked((ushort)source.Int32Data[index]));
                        break;
                    case 6: BinaryPrimitives.WriteInt32LittleEndian(destination, source.Int32Data[index]); break;
                    case 7: BinaryPrimitives.WriteInt64LittleEndian(destination, source.Int64Data[index]); break;
                    case 11: BinaryPrimitives.WriteDoubleLittleEndian(destination, source.DoubleData[index]); break;
                    case 12: BinaryPrimitives.WriteUInt32LittleEndian(destination, unchecked((uint)source.Uint64Data[index])); break;
                    case 13: BinaryPrimitives.WriteUInt64LittleEndian(destination, source.Uint64Data[index]); break;
                    default: throw new NotSupportedException("Unsupported ONNX initializer type.");
                }
            }
        }
    }
}
