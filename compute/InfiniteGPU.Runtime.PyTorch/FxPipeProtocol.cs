using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.Runtime.PyTorch;

/// <summary>Version 1. Existing four-word instructions stay unchanged. ATen appends bounded typed metadata.</summary>
internal static class FxPipeProtocol
{
    internal const int Request = 0x01584649;
    internal const int Reply = 0x01584652;
    internal const int RequestWords = 6;
    private const int TensorWords = 10;
    // Each direction has the same aggregate budget as the Python tensor codec.
    // Region workspace and the metadata frame are accounted for separately.
    private const int MaxPayload = FxTensor.MaximumBytes;
    private const int StepWords = 4;
    private const int MaxCall = 4096;
    // Allow ordinary typed metadata for every step in a full region. The per-call
    // limit prevents a single malformed attributes object from consuming the frame.
    private const int MaxMetadata = TensorRegion.MaximumSteps * 512;
    private static readonly JsonSerializerOptions CallFormat = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8
    };

    internal static void ValidateCounts(int inputs, int steps, int outputs)
    {
        if (!FxRegion.ValidSize(inputs, steps, outputs))
            throw new InvalidDataException("Invalid FX invocation size.");
    }

    internal static byte[] Encode(FxRegion region, int sequence)
    {
        ValidateCounts(region.InputCount, region.Steps.Count, region.Outputs.Count);
        var words = new int[RequestWords + StepWords * region.Steps.Count + region.Outputs.Count];
        words[0] = Request;
        words[1] = sequence;
        words[2] = region.Id;
        words[3] = region.InputCount;
        words[4] = region.Steps.Count;
        words[5] = region.Outputs.Count;
        int offset = RequestWords;
        int next = region.InputCount;
        using var metadata = new MemoryStream();
        foreach (var step in region.Steps)
        {
            step.Validate(next++);
            words[offset++] = (int)step.Op;
            words[offset++] = step.Input;
            if (step.Call != null)
            {
                var payload = JsonSerializer.SerializeToUtf8Bytes(step.Call, CallFormat);
                if (payload.Length > MaxCall || metadata.Length + payload.Length > MaxMetadata)
                    throw new InvalidDataException("ATen request metadata exceeds quota.");
                metadata.Write(payload);
                words[offset++] = -3;
                words[offset++] = payload.Length;
                continue;
            }
            words[offset++] = step.Other ?? (step.Scalar.HasValue ? -2 : -1);
            words[offset++] = BitConverter.SingleToInt32Bits(step.Scalar ?? 0);
        }
        foreach (int output in region.Outputs) words[offset++] = output;
        var binary = Pack(words);
        if (metadata.Length == 0) return binary;
        int start = binary.Length;
        Array.Resize(ref binary, checked(start + (int)metadata.Length));
        metadata.GetBuffer().AsSpan(0, (int)metadata.Length).CopyTo(binary.AsSpan(start));
        return binary;
    }

    internal static async Task<FxRegion?> ReadRegionAsync(Stream stream, int expected, CancellationToken ct)
    {
        byte[] head = new byte[RequestWords * sizeof(int)];
        if (await stream.ReadAsync(head.AsMemory(0, 1), ct).ConfigureAwait(false) == 0) return null;
        await stream.ReadExactlyAsync(head.AsMemory(1), ct).ConfigureAwait(false);
        var header = Unpack(head);
        if (header[0] != Request || header[1] != expected || header[2] < 0)
            throw new InvalidDataException("Unexpected FX request.");
        int inputs = header[3], count = header[4], outputs = header[5];
        ValidateCounts(inputs, count, outputs);
        int[] body = await ReadWordsAsync(stream, count * StepWords + outputs, ct).ConfigureAwait(false);
        var steps = new FxStep[count];
        int remaining = MaxMetadata;
        for (int i = 0, offset = 0; i < count; i++)
        {
            var op = (FxOp)body[offset++];
            int input = body[offset++], other = body[offset++], bits = body[offset++];
            float literal = BitConverter.Int32BitsToSingle(bits);
            int next = inputs + i;
            if (op == FxOp.Aten)
            {
                if (other != -3 || bits is < 1 or > MaxCall || (remaining -= bits) < 0)
                    throw new InvalidDataException("Invalid ATen request metadata.");
                byte[] payload = new byte[bits];
                await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
                try { steps[i] = new(op, input, Call: JsonSerializer.Deserialize<FxAtenCall>(payload, CallFormat)); }
                catch (JsonException) { throw new InvalidDataException("Invalid ATen arguments."); }
                steps[i].Validate(next);
                continue;
            }
            if (other < -2 || other != -2 && bits != 0)
                throw new InvalidDataException("Invalid FX operation.");
            steps[i] = new(op, input, other >= 0 ? other : null, other == -2 ? literal : null);
            steps[i].Validate(next);
        }
        int[] returns = body[(count * StepWords)..];
        if (returns.Any(slot => (uint)slot >= inputs + count))
            throw new InvalidDataException("Unknown FX output slot.");
        return new(header[2], inputs, steps, returns);
    }

    internal static async Task WriteTensorsAsync(Stream stream, IReadOnlyList<FxTensor> tensors, CancellationToken ct,
        FxRegion? response = null)
    {
        var words = new int[TensorWords];
        int remaining = MaxPayload;
        for (int i = 0; i < tensors.Count; ++i)
        {
            var tensor = tensors[i];
            ct.ThrowIfCancellationRequested();
            if (MayBeEmpty(response, i, tensor.Type, tensor.Shape)) tensor.ValidateResult();
            else tensor.Validate();
            if ((remaining -= tensor.Data.Length) < 0) throw new InvalidDataException("FX payload exceeds quota.");
            Array.Clear(words);
            words[0] = (int)tensor.Type;
            // The low byte stores rank. A nonzero high field is a one-based affine channel axis.
            words[1] = tensor.Shape.Length | ((tensor.ChannelAxis + 1 ?? 0) << 8);
            tensor.Shape.CopyTo(words, 2);
            await stream.WriteAsync(Pack(words), ct).ConfigureAwait(false);
            await stream.WriteAsync(tensor.Data, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<FxTensor[]> ReadTensorsAsync(Stream stream, int count, CancellationToken ct,
        FxRegion? response = null)
    {
        var tensors = new FxTensor[count];
        int remaining = MaxPayload;
        for (int i = 0; i < count; i++)
        {
            var words = await ReadWordsAsync(stream, TensorWords, ct).ConfigureAwait(false);
            var type = (FxElementType)words[0];
            int rank = words[1] & 255;
            int? channelAxis = (words[1] >> 8) == 0 ? null : (words[1] >> 8) - 1;
            if ((uint)rank > 8 || words.AsSpan(2 + rank).ContainsAnyExcept(0))
                throw new InvalidDataException("Invalid FX dimensions.");
            int[] shape = words[2..(2 + rank)];
            bool selection = MayBeEmpty(response, i, type, shape);
            int length = selection ? FxTensor.ResultByteCount(type, shape, channelAxis) :
                FxTensor.ByteCount(type, shape, channelAxis);
            if ((remaining -= length) < 0) throw new InvalidDataException("FX payload exceeds quota.");
            var tensor = new FxTensor(type, shape, new byte[length]) { ChannelAxis = channelAxis };
            await stream.ReadExactlyAsync(tensor.Data, ct).ConfigureAwait(false);
            if (selection) tensor.ValidateResult();
            else tensor.Validate();
            tensors[i] = tensor;
        }
        return tensors;
    }

    // Empty dimensions are reserved for these terminal results only. Requests
    // and ordinary tensor replies retain the non-empty protocol invariant.
    private static bool MayBeEmpty(FxRegion? response, int port, FxElementType type, ReadOnlySpan<int> shape)
    {
        if (response == null || (uint)port >= (uint)response.Outputs.Count) return false;
        int step = response.Outputs[port] - response.InputCount;
        if ((uint)step >= (uint)response.Steps.Count) return false;
        var call = response.Steps[step].Call;
        if (response.Outputs.Count == 1 && step == response.Steps.Count - 1)
        {
            if (call is { Name: "set", Overload: "", Slots.Length: 1 } &&
                type == FxElementType.Float32 && shape is [0]) return true;
            if (step > 0 && call is { Name: "clone", Overload: "", Slots: [var previous], Map: null,
                    Arguments.Values: [InfiniteGPU.Formats.PyTorch.AtenText { Name: "memory_format", Value: "contiguous_format" }] }
                && previous == step + response.InputCount - 1)
            {
                var producer = response.Steps[step - 1].Call;
                if (producer is { Name: "set_", Overload: "", Slots.Length: 1 } or
                    { Name: "set", Overload: "out", Slots.Length: 2 })
                    return type == FxElementType.Float32 && shape is [0];
                if (producer is { Name: "nonzero", Overload: "out", Slots.Length: 2 })
                    return type == FxElementType.Int64 && shape is [0, >= 1 and <= 8];
                if (producer is { Name: "masked_select", Overload: "out", Slots.Length: 3 })
                    return type is FxElementType.Float32 or FxElementType.Int64 or FxElementType.Bool && shape is [0];
            }
        }
        if (call is { Name: "argwhere" or "nonzero" or "masked_select", Overload: "" }) return true;
        // A tuple result has one Int64 vector per input axis, including zero-length
        // vectors. FxBinding checks common cardinality and coordinate order.
        return type == FxElementType.Int64 && shape is [0] &&
            call is { Name: "nonzero_numpy" or "where", Overload: "", Slots.Length: 1, Parts: >= 1 and <= 8 } &&
            (uint)call.Output < (uint)call.Parts;
    }

    internal static byte[] Pack(ReadOnlySpan<int> words)
    {
        var bytes = new byte[words.Length * sizeof(int)];
        for (int i = 0; i < words.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(i * sizeof(int)), words[i]);
        return bytes;
    }

    internal static async Task<int[]> ReadWordsAsync(Stream stream, int count, CancellationToken ct)
    {
        var bytes = new byte[count * sizeof(int)];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return Unpack(bytes);
    }

    private static int[] Unpack(byte[] bytes)
    {
        var words = new int[bytes.Length / sizeof(int)];
        for (int i = 0; i < words.Length; i++)
            words[i] = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i * sizeof(int)));
        return words;
    }
}
