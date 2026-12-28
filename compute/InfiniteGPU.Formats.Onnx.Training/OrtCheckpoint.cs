using System.Runtime.InteropServices;
using Google.FlatBuffers;
using global::Onnx;

namespace InfiniteGPU.Formats.Onnx.Training;

/// <summary>Initial FP32 parameters in ORT's on-device training checkpoint format, version 2.
/// Field numbers follow ort.fbs (Tensor) and ort_training_checkpoint.fbs (ModuleState, Checkpoint).
/// Frozen parameters and optimizer slots do not belong to a stateless SGD checkpoint.</summary>
internal static class OrtCheckpoint
{
    internal static byte[] Write(IReadOnlyList<TensorProto> parameters, long limit, CancellationToken ct)
    {
        if (parameters.Count is < 1 or > OnnxEnvelope.MaxEndpoints || !BitConverter.IsLittleEndian)
            throw Invalid();

        // Bound both the payload and the builder before making a copy of the trainable state.
        long payload = 0, capacity = 192;
        var sizes = new int[parameters.Count];
        for (int i = 0; i < parameters.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var value = parameters[i];
            int length = Bytes(value);
            sizes[i] = length;
            payload += length;
            capacity += 128L + length + sizeof(long) * value.Dims.Count + System.Text.Encoding.UTF8.GetByteCount(value.Name);
            if (payload > limit || capacity > Array.MaxLength) throw Invalid();
        }

        var writer = new FlatBufferBuilder((int)capacity);
        var offsets = new int[parameters.Count];
        for (int i = 0; i < parameters.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            offsets[i] = Tensor(writer, parameters[i], sizes[i], ct);
        }

        int trained = Tables(writer, offsets), frozen = Tables(writer, []);
        writer.StartTable(4);
        writer.AddOffset(0, trained, 0);
        writer.AddOffset(1, frozen, 0);
        int module = writer.EndTable();
        writer.StartTable(4);
        writer.AddInt(0, 2, 0);
        writer.AddOffset(1, module, 0);
        writer.Finish(writer.EndTable(), "ODTC");
        if (writer.Offset > limit) throw Invalid();
        return writer.SizedByteArray();
    }

    private static int Tables(FlatBufferBuilder writer, ReadOnlySpan<int> tables)
    {
        writer.StartVector(sizeof(int), tables.Length, sizeof(int));
        for (int i = tables.Length - 1; i >= 0; i--) writer.AddOffset(tables[i]);
        return writer.EndVector().Value;
    }

    private static int Bytes(TensorProto value)
    {
        if (value.DataType != (int)TensorProto.Types.DataType.Float || string.IsNullOrWhiteSpace(value.Name) ||
            value.DataLocation != TensorProto.Types.DataLocation.Default || value.ExternalData.Count > 0 ||
            value.Segment != null || value.Int32Data.Count + value.Int64Data.Count + value.DoubleData.Count +
            value.StringData.Count + value.Uint64Data.Count > 0 || value.Dims.Count > TensorLayout.MaxRank)
            throw Invalid();

        int bytes = sizeof(float);
        foreach (long axis in value.Dims)
        {
            if (axis < 1 || axis > int.MaxValue / bytes) throw Invalid();
            bytes *= (int)axis;
        }
        if (value.RawData.IsEmpty ? value.FloatData.Count != bytes / sizeof(float)
            : value.RawData.Length != bytes || value.FloatData.Count != 0) throw Invalid();
        return bytes;
    }

    private static int Tensor(FlatBufferBuilder writer, TensorProto value, int bytes, CancellationToken ct)
    {
        int name = writer.CreateString(value.Name).Value;
        writer.StartVector(sizeof(long), value.Dims.Count, sizeof(long));
        for (int d = value.Dims.Count - 1; d >= 0; d--) writer.AddLong(value.Dims[d]);
        int shape = writer.EndVector().Value;

        writer.StartVector(1, bytes, sizeof(float));
        if (value.RawData.IsEmpty)
        {
            for (int i = value.FloatData.Count - 1; i >= 0; i--)
            {
                if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
                float item = value.FloatData[i];
                if (!float.IsFinite(item)) throw Invalid();
                writer.AddFloat(item);
            }
        }
        else
        {
            var values = MemoryMarshal.Cast<byte, float>(value.RawData.Span);
            for (int i = 0; i < values.Length; i++)
            {
                if ((i & 65535) == 0) ct.ThrowIfCancellationRequested();
                if (!float.IsFinite(values[i])) throw Invalid();
            }
            if (MemoryMarshal.TryGetArray(value.RawData.Memory, out var segment)) writer.Add(segment);
            else writer.Add(value.RawData.ToByteArray());
        }
        int data = writer.EndVector().Value;
        writer.StartTable(7);
        writer.AddOffset(0, name, 0);
        writer.AddOffset(2, shape, 0);
        writer.AddInt(3, value.DataType, 0);
        writer.AddOffset(4, data, 0);
        return writer.EndTable();
    }

    private static InvalidDataException Invalid() =>
        new("The initial SGD parameters must be finite, self-contained FP32 tensors within the checkpoint limit.");
}
