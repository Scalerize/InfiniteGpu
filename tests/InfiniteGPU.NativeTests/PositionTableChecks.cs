using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

internal static partial class PositionTableChecks
{
    internal static void Verify(bool large)
    {
        set_num_threads(1);
        using var offline = no_grad();
        VerifyRange();
        VerifyBoundedReads();
        VerifyPhases(false);
        VerifyPhases(true);
        VerifyStorage(large);
        Console.WriteLine("PASS position ranges, aliases, tiled reads, ordered phases, cancellation and retention.");
    }

    private static void VerifyRange()
    {
        using var scope = NewDisposeScope();
        const int count = 5, width = 8, first = int.MaxValue - count;
        var source = ones(2, width, count).transpose(1, 2);
        var original = source.clone();
        var rows = new VirtualRows(width);
        var table = new PositionTable(rows);
        var sum = table.Add(source, first, default);
        Check(sum, first);
        Equal(source, original);
        Require(rows.Read.SequenceEqual([(first, count)]), "Requested rows outside the prefix.");
        var copy = original.clone();
        table.AddInPlace(copy, first, default);
        Equal(copy, sum);
        Check(table.Add(source, 7, default), 7);
        Invalid(() => table.Add(source, -1, default));
        Invalid(() => table.Add(source, first + 1, default));
        Invalid(() => table.Add(source.narrow(-1, 0, width - 1), 0, default));
        Invalid(() => new PositionTable(ones(2, 4, 3)));
        Require(rows.Read.Count == 3, "An invalid range triggered a read.");

        var indexed = new ScheduledRows(width);
        Equal(new PositionTable(indexed).Add(source, first, default), sum);
        Require(indexed.Gathers == 1 && indexed.Read.Count == 0, "A position lookup bypassed ordered phases.");
    }

    private static void VerifyBoundedReads()
    {
        using var scope = NewDisposeScope();
        const int width = 1024, tile = PipelinePlanner.ConversionBufferBytes / sizeof(float) / width;
        var input = ones(tile + 5, width);
        var rows = new VirtualRows(width);
        Check(new PositionTable(rows).Add(input, 15, default), 15);
        Require(rows.Read.SequenceEqual([(15, tile), (15 + tile, 5)]), "Position reader exceeded its tile.");
        using var interrupted = new CancellationTokenSource();
        var interruptible = new VirtualRows(width) { OnRead = interrupted.Cancel };
        var positions = new PositionTable(interruptible);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try { positions.Add(input, 15, interrupted.Token); }
            catch (OperationCanceledException) when (interrupted.IsCancellationRequested) { continue; }
            throw new InvalidDataException("Position read ignored cancellation.");
        }
        Require(interruptible.Read.Count == 1, "Read data after cancellation.");
        Equal(input, ones(tile + 5, width));
    }

    private static float Pattern(int row, int column) => (row % 13 + column % 7 - 6) * .125f;

    private static void Check(Tensor result, int first)
    {
        using var scope = NewDisposeScope();
        int width = checked((int)result.size(-1)), count = checked((int)result.size(-2));
        var values = MemoryMarshal.Cast<byte, float>(result.to(ScalarType.Float32).contiguous().bytes);
        for (int i = 0; i < values.Length; i++)
            if (values[i] != 1 + Pattern(first + i / width % count, i % width))
                throw new InvalidDataException($"Wrong learned position at element {i}.");
    }

    private static void Equal(Tensor actual, Tensor expected)
    {
        using var scope = NewDisposeScope();
        Require(actual.shape.SequenceEqual(expected.shape) && (actual - expected).abs().max().item<float>() == 0,
            "The position table changed its input or produced an inconsistent sum.");
    }

    private static void Invalid(Action operation)
    {
        try { operation(); }
        catch (InvalidDataException) { return; }
        throw new InvalidDataException("An invalid position table or range was accepted.");
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private class VirtualRows(int width) : IMatrixRows
    {
        public int Rows => int.MaxValue;
        public int Columns => width;
        public List<(int First, int Count)> Read { get; } = [];
        internal Action? OnRead { get; init; }

        public void ReadRows(int first, int count, Span<float> target, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Require(first >= 0 && count <= Rows - first && count * (long)Columns == target.Length &&
                target.Length <= PipelinePlanner.ConversionBufferBytes / sizeof(float), "Unbounded position request.");
            Read.Add((first, count));
            for (int i = 0; i < target.Length; i++) target[i] = Pattern(first + i / Columns, i % Columns);
            OnRead?.Invoke();
        }

        public void Dispose() { }
    }

    private sealed class ScheduledRows(int width) : VirtualRows(width), IIndexedMatrixRows
    {
        internal int Gathers { get; private set; }

        public void Gather(ReadOnlySpan<int> indices, Span<float> target, CancellationToken cancellation)
        {
            cancellation.ThrowIfCancellationRequested();
            Gathers++;
            for (int i = 0; i < target.Length; i++) target[i] = Pattern(indices[i / Columns], i % Columns);
        }
    }
}
