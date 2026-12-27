using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Storage;

/// <summary>Canonical FP32 safetensors layout shared by the trainer, the broker and a worker
/// resuming an adapter with different cuts. The header uses ordinal tensor names, so adjacent
/// layer numbers are not necessarily adjacent on disk (for example 1, 10, 11, 2).</summary>
public sealed partial class AdapterCheckpoint
{
    public readonly record struct Matrix(int Layer, string Name, int Rows, int Columns)
    {
        internal long Length => checked((long)Rows * Columns * sizeof(float));
    }

    internal readonly record struct Block(int Layer, long Offset, long Length, int FirstMatrix);

    private readonly byte[] _header;
    private readonly Block[] _blocks;
    private readonly Matrix[] _matrices;
    public ReadOnlySpan<Matrix> Matrices => _matrices;
    internal LayerRange Layers { get; }
    internal int HeaderLength => _header.Length;
    internal ReadOnlySpan<byte> Header => _header;
    internal Block GetBlock(int layer) => _blocks[layer - Layers.Start];
    public long Length { get; }

    public AdapterCheckpoint(StageDefinition stage)
    {
        Layers = stage.Layers;
        var shape = stage.Config.Shape;
        Layers.Validate(shape.Layers);
        int rank = stage.Workload.AdapterRank;
        ArgumentOutOfRangeException.ThrowIfLessThan(rank, 1);
        if (Layers.Slice is { } slice)
        {
            if (shape.Latent != null || shape.Hybrid?.Feedback != null ||
                shape.CrossAttention != null)
                throw new InvalidDataException("This adapter cannot be divided across workers.");
            if (stage.Workload.Training) slice.ValidateAssignment(shape, stage.Workload, Layers);
            if (!stage.Workload.Training || slice.Index != 0) shape = slice.Local(shape);
        }
        bool empty = AdapterLayout.Empty(shape, Layers);
        _matrices = empty ? [] : new Matrix[checked(Layers.Count * 4)];
        int index = 0;
        for (int layer = Layers.Start; !empty && layer < Layers.End; layer++)
        {
            var targets = AdapterLayout.Layer(shape, layer);
            Add(layer, targets.First);
            Add(layer, targets.Second);
        }
        Array.Sort(_matrices, static (x, y) => string.CompareOrdinal(x.Name, y.Name));
        _header = Encode(_matrices);
        _blocks = empty ? [] : new Block[Layers.Count];
        long position = _header.Length;
        for (int i = 0; i < _matrices.Length; i++)
        {
            var matrix = _matrices[i];
            ref var block = ref _blocks[matrix.Layer - Layers.Start];
            if (block.Length == 0) block = new(matrix.Layer, position, 0, i);
            if (block.Offset + block.Length != position)
                throw new InvalidDataException("A checkpoint must group all factors of the same layer.");
            block = block with { Length = checked(block.Length + matrix.Length) };
            position = checked(position + matrix.Length);
        }
        Length = position;

        void Add(int layer, AdapterTarget target)
        {
            _matrices[index++] = new(layer, target.CheckpointPrefix + "lora_A.weight", rank, target.Input);
            _matrices[index++] = new(layer, target.CheckpointPrefix + "lora_B.weight", target.Output, rank);
        }
    }

    private static byte[] Encode(Matrix[] matrices)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        long offset = 0;
        foreach (var matrix in matrices)
        {
            writer.WriteStartObject(matrix.Name);
            writer.WriteString("dtype", "F32");
            writer.WriteStartArray("shape");
            writer.WriteNumberValue(matrix.Rows);
            writer.WriteNumberValue(matrix.Columns);
            writer.WriteEndArray();
            writer.WriteStartArray("data_offsets");
            writer.WriteNumberValue(offset);
            offset = checked(offset + matrix.Length);
            writer.WriteNumberValue(offset);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
        writer.Flush();
        int length = checked((buffer.WrittenCount + 7) & ~7);
        var header = new byte[checked(8 + length)];
        BinaryPrimitives.WriteInt64LittleEndian(header, length);
        buffer.WrittenSpan.CopyTo(header.AsSpan(8));
        header.AsSpan(8 + buffer.WrittenCount).Fill((byte)' ');
        return header;
    }

    public byte[] Allocate(out int offset)
    {
        if (Length > Array.MaxLength)
            throw new InvalidOperationException("The adapter exceeds the local frame size. Split the stage across more workers.");
        var file = GC.AllocateUninitializedArray<byte>((int)Length);
        _header.CopyTo(file, 0);
        offset = HeaderLength;
        return file;
    }

    /// <summary>Digests are indexed by logical layer, independent of the order on disk.</summary>
    public byte[] LayerHashes(ReadOnlySpan<byte> file)
    {
        if (file.Length != Length || !file.StartsWith(_header))
            throw new InvalidDataException("Unexpected adapter layout.");
        var hashes = new byte[checked(_blocks.Length * SHA256.HashSizeInBytes)];
        for (int i = 0; i < _blocks.Length; i++)
        {
            var block = _blocks[i];
            SHA256.HashData(file.Slice((int)block.Offset, (int)block.Length),
                hashes.AsSpan(i * SHA256.HashSizeInBytes, SHA256.HashSizeInBytes));
        }
        return hashes;
    }
}
