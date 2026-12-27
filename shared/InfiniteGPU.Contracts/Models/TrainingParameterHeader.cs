using System.Buffers.Binary;

namespace InfiniteGPU.Contracts.Models;

/// <summary>Bind the FP32 payload to one graph and parent checkpoint. A global header names the
/// completed round. A worker header names a shard of the current round.</summary>
public static class TrainingParameterHeader
{
    public static void Write(Span<byte> header, int count, int index, string graph, string source, bool global = false)
    {
        if (header.Length != TrainingCheckpointEncoding.HeaderBytes || count < 1 || index < 0 ||
            !TrainingShardPlanner.IsDigest(graph) || !TrainingShardPlanner.IsDigest(source))
            throw new InvalidDataException("Invalid training parameter header.");
        (global ? "IGPUGA01"u8 : "IGPUFP01"u8).CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], count);
        BinaryPrimitives.WriteInt32LittleEndian(header[12..], index);
        Convert.FromHexString(graph).CopyTo(header[16..48]);
        Convert.FromHexString(source).CopyTo(header[48..80]);
    }

    public static void ValidateGlobal(ReadOnlySpan<byte> header, long bytes, int elements,
        TrainingRoundDto round, string graph)
    {
        if (round.ParameterParentSha256 is not { } parent || round.Index < 1)
            throw new InvalidDataException("A global vector must follow a committed training update.");
        Span<byte> expected = stackalloc byte[TrainingCheckpointEncoding.HeaderBytes];
        Write(expected, elements, round.Index - 1, graph, parent, global: true);
        if (bytes != (long)elements * sizeof(float) + expected.Length || !header.SequenceEqual(expected))
            throw new InvalidDataException("Global vector header or length mismatch.");
    }
}
