using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace InfiniteGPU.Training;

/// <summary>Length-delimited control frames followed by raw payloads. A header can never consume body bytes.</summary>
internal static class TrainingWire
{
    internal const int FragmentBytes = 64 * 1024;
    internal const int EventBytes = 64 * 1024;
    internal const int CommandBytes = 4 * 1024 * 1024;
    private const uint Version = 0x01544749; // IGT, version 1
    // A v1 child would ignore Shared and slice a coincidentally sized tensor.
    // Keep every ordinary frame unchanged, and require v2 for this extension.
    private const uint SharedVersion = 0x02544749;
    private const int HeaderBytes = 8;

    internal static async Task<T> ReadAsync<T>(Stream input, JsonTypeInfo<T> type, int limit, CancellationToken token)
        where T : class
    {
        var header = new byte[HeaderBytes];
        await input.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int size = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (version != Version && (version != SharedVersion || typeof(T) != typeof(TrainingRequest)) ||
            size < 1 || size > limit)
            throw new InvalidDataException("Invalid training control frame.");
        var payload = GC.AllocateUninitializedArray<byte>(size);
        await input.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        var value = JsonSerializer.Deserialize(payload, type) ?? throw new InvalidDataException("Missing training control payload.");
        if (value is TrainingRequest command && RequestVersion(command) != version)
            throw new InvalidDataException("Training tensor roles disagree with the control frame.");
        return value;
    }

    internal static async Task WriteRequestAsync(Stream output, TrainingRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var buffer = new CommandBuffer();
        using (var json = new Utf8JsonWriter(buffer))
            JsonSerializer.Serialize(json, request, TrainingJson.Default.TrainingRequest);
        var payload = buffer.Content;
        var header = new byte[HeaderBytes];
        Header(header, payload.Length, CommandBytes, RequestVersion(request));
        await output.WriteAsync(header, token).ConfigureAwait(false);
        await WritePayloadAsync(output, payload, token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    // Guard while encoding. A list of long, escaped tensor names must not allocate an unbounded
    // JSON body in the desktop process before the length header can be checked.
    private sealed class CommandBuffer : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _buffer = new();
        internal ReadOnlyMemory<byte> Content => _buffer.WrittenMemory;

        public void Advance(int count)
        {
            Check(count);
            _buffer.Advance(count);
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Check(sizeHint);
            return _buffer.GetMemory(sizeHint);
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Check(sizeHint);
            return _buffer.GetSpan(sizeHint);
        }

        private void Check(int growth)
        {
            if (growth < 0 || growth > CommandBytes - _buffer.WrittenCount)
                throw new InvalidDataException("Training command is too large.");
        }
    }

    internal static void SendEvent(Stream output, TrainingEvent value)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, TrainingJson.Default.TrainingEvent);
        Span<byte> header = stackalloc byte[HeaderBytes];
        Header(header, payload.Length, EventBytes);
        output.Write(header);
        output.Write(payload);
        output.Flush();
    }

    private static uint RequestVersion(TrainingRequest command)
    {
        if (command.Job?.Tensors == null) throw new InvalidDataException("Missing training tensors.");
        return Array.Exists(command.Job.Tensors, t => t is { Shared: true }) ? SharedVersion : Version;
    }

    private static void Header(Span<byte> header, int size, int limit, uint version = Version)
    {
        if (size < 1 || size > limit) throw new InvalidDataException("Training control frame is too large.");
        BinaryPrimitives.WriteUInt32LittleEndian(header, version);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], size);
    }

    internal static async Task WritePayloadAsync(Stream output, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        while (!bytes.IsEmpty)
        {
            token.ThrowIfCancellationRequested();
            int length = Math.Min(bytes.Length, FragmentBytes);
            await output.WriteAsync(bytes[..length], token).ConfigureAwait(false);
            bytes = bytes[length..];
        }
    }
}
