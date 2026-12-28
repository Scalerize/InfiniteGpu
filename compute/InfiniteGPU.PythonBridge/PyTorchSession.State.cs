using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridge;

public sealed unsafe partial class PyTorchSession
{
    private byte[]? _initialState;
    private bool _saveState;

    // Snapshot once before running the forward pass. PyTorch uses the first path of a
    // shared parameter for gradients. Keep that path and do not update aliases twice.
    private byte[] CaptureState(Frame frame, nint module)
    {
        var stateMethod = frame.Attr(frame.Attr(frame.Attr(_torch, "nn"), "Module"), "state_dict");
        var state = frame.CallNamed(stateMethod, module, ("keep_vars", frame.Boolean(true)));
        var tensors = new Tensors(frame, _torch);
        var names = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<nint>();
        var payloads = new List<byte[]>();
        int remaining = FxTensor.MaximumBytes;
        var header = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(header);
        writer.WriteStartObject();
        foreach (var pair in frame.Items(frame.Invoke(state, "items"), 1024))
        {
            _token.ThrowIfCancellationRequested();
            string name = Frame.Name(frame.Item(pair, 0));
            if (name.Length is < 1 or > 512 || name == "__metadata__" || !names.Add(name) ||
                name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
                throw new InvalidDataException("Invalid checkpoint tensor name.");
            nint value = frame.Item(pair, 1);
            if (!seen.Add(value)) continue;
            int start = FxTensor.MaximumBytes - remaining;
            var tensor = tensors.Read(value, ref remaining);
            payloads.Add(tensor.Data);
            writer.WriteStartObject(name);
            writer.WriteString("dtype", tensor.Type switch
            {
                FxElementType.Float32 => "F32", FxElementType.Int64 => "I64",
                FxElementType.Int32 => "I32", FxElementType.Bool => "BOOL",
                _ => throw new InvalidDataException("Invalid checkpoint tensor type.")
            });
            writer.WriteStartArray("shape");
            foreach (int d in tensor.Shape) writer.WriteNumberValue(d);
            writer.WriteEndArray();
            writer.WriteStartArray("data_offsets");
            writer.WriteNumberValue(start);
            writer.WriteNumberValue(FxTensor.MaximumBytes - remaining);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.Flush();
        int length = (header.WrittenCount + 7) & ~7;
        if (payloads.Count == 0 || remaining < length + 8)
            throw new InvalidDataException("Empty or oversized dynamic checkpoint.");
        byte[] bytes = new byte[8 + length + FxTensor.MaximumBytes - remaining];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, length);
        bytes.AsSpan(8, length).Fill((byte)' ');
        header.WrittenSpan.CopyTo(bytes.AsSpan(8));
        int offset = length + 8;
        foreach (var payload in payloads)
        {
            payload.CopyTo(bytes, offset);
            offset += payload.Length;
        }
        return bytes;
    }
}
