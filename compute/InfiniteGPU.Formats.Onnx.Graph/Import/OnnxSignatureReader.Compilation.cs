using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Google.Protobuf;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed record IndexedOnnx(byte[] Metadata, IReadOnlyDictionary<string, Stream> Streams);

internal sealed partial class OnnxSignatureReader
{
    // Replace top-level raw_data with offsets into the immutable, already downloaded file.
    // The reduced graph still passes the ordinary envelope and shape validation. No path,
    // URL or pre-existing external reference from a submitted model is followed.
    internal async Task<IndexedOnnx> IndexForCompilationAsync(int maximumHeaderBytes = OnnxEnvelope.MaxCompilationHeaderBytes)
    {
        token.ThrowIfCancellationRequested();
        if (!source.CanRead || !source.CanSeek || source.Length <= 0 || source.Position != 0)
            throw new InvalidDataException("A fresh, seekable ONNX stream is required.");
        long length = source.Length;
        var edits = new List<OnnxEdit>();
        string packageKey = Guid.NewGuid().ToString("N");
        long delta = 0;
        bool seen = false;
        while (NextMessage(length, out int field, out long next))
        {
            if (field == ModelProto.GraphFieldNumber)
            {
                if (seen) throw Invalid();
                seen = true;
                long prefix = LengthPosition, content = source.Position;
                int count = 0;
                while (NextMessage(next, out int kind, out long end))
                {
                    if (kind == GraphProto.InitializerFieldNumber)
                    {
                        if (++count > 65536) throw OnnxEnvelope.Limits();
                        delta = checked(delta + Detach(LengthPosition, source.Position, end));
                    }
                    Skip(end);
                }
                if (delta != 0)
                {
                    var size = VarintBytes(checked(next - content + delta));
                    edits.Insert(0, new(prefix, content, size, null));
                    delta += size.Length - (content - prefix);
                }
            }
            Skip(next);
        }
        long total = checked(length + delta);
        if (!seen || total is <= 0 or > OnnxEnvelope.MaxCompilationHeaderBytes || total > maximumHeaderBytes)
            throw OnnxEnvelope.Limits();
        var bytes = GC.AllocateUninitializedArray<byte>((int)total);
        using var output = new MemoryStream(bytes, writable: true);
        output.SetLength(0);
        await new OnnxPackage(length, total, edits).WriteAsync(source, output, [], token).ConfigureAwait(false);
        return new(bytes, new Dictionary<string, Stream>(StringComparer.Ordinal) { [packageKey] = source });

        long Detach(long prefix, long start, long end)
        {
            OnnxEdit? raw = null, location = null;
            bool stored = false;
            while (NextField(end, out int field, out long next, out ulong? value))
            {
                switch (field)
                {
                    case TensorProto.ExternalDataFieldNumber:
                        throw new InvalidDataException("An uploaded ONNX graph must be self-contained.");
                    case TensorProto.DataLocationFieldNumber:
                        if (value != 0 || location != null) throw Invalid();
                        location = new(FieldPosition, next, [], null);
                        break;
                    case TensorProto.RawDataFieldNumber:
                        if (value.HasValue || stored) throw Invalid();
                        stored = true;
                        long count = next - source.Position;
                        if (count > 128)
                        {
                            var descriptor = new TensorProto
                            {
                                DataLocation = TensorProto.Types.DataLocation.External,
                                ExternalData =
                                {
                                    new StringStringEntryProto { Key = "location", Value = packageKey },
                                    new StringStringEntryProto { Key = "offset", Value = source.Position.ToString(CultureInfo.InvariantCulture) },
                                    new StringStringEntryProto { Key = "length", Value = count.ToString(CultureInfo.InvariantCulture) }
                                }
                            };
                            raw = new(FieldPosition, next, descriptor.ToByteArray(), null);
                        }
                        break;
                }
                Skip(next);
            }
            if (raw == null) return 0;
            long delta = raw.Replacement.Length - (raw.End - raw.Start);
            if (location != null) delta -= location.End - location.Start;
            var size = VarintBytes(checked(end - start + delta));
            edits.Add(new(prefix, start, size, null));
            if (location != null && location.Start < raw.Start) edits.Add(location);
            edits.Add(raw);
            if (location != null && location.Start > raw.Start) edits.Add(location);
            return delta + size.Length - (start - prefix);
        }
    }
}
