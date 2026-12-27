namespace InfiniteGPU.Compute.Operators;

/// <summary>A directed block in the collective. The packed ordering is the same at
/// both ends, although the two local row strides and row counts can differ.</summary>
public readonly record struct TensorMovement(int Sender, int Receiver, TensorRegion Read, TensorRegion Write)
{
    internal TensorMovement Reverse() => new(Receiver, Sender, Write, Read);
}

/// <summary>Logical movements between ranks, independent of the model, kernel and transport.
/// Every producer and consumer has one contiguous local buffer, possibly empty on ranks
/// outside a sharded layout. Cuts form an exact partition, including after a change of rank count.</summary>
public sealed partial class TensorCollective
{
    // Bound the routing table before allocating it, including an all-to-all mesh.
    public const int MaximumParticipants = 256;
    public Exchange Operation { get; }
    public IReadOnlyList<TensorMovement> Movements { get; }
    public IReadOnlyList<int> Inputs { get; }
    public IReadOnlyList<int> Outputs { get; }
    public bool Reduces => Operation is Exchange.Sum or Exchange.ReduceScatter;

    private TensorCollective(Exchange operation, int ranks, IEnumerable<TensorMovement> movements)
    {
        Operation = operation;
        var inputs = new int[ranks];
        var outputs = new int[ranks];
        var table = new List<TensorMovement>();
        foreach (var move in movements)
        {
            if (move.Read.Elements != move.Write.Elements || move.Read.Elements < 1)
                throw new InvalidDataException("Mismatched exchange fragments.");
            inputs[move.Sender] = move.Read.Storage;
            outputs[move.Receiver] = move.Write.Storage;
            table.Add(move);
        }
        // Keep a deterministic reduction order both for the primal and its transpose.
        table.Sort(static (a, b) => a.Sender != b.Sender ?
            a.Sender.CompareTo(b.Sender) : a.Receiver.CompareTo(b.Receiver));
        Movements = table.AsReadOnly();
        Inputs = Array.AsReadOnly(inputs);
        Outputs = Array.AsReadOnly(outputs);
    }

    public TensorCollective Adjoint() =>
        new(Operation.Adjoint(), Inputs.Count, Movements.Select(static m => m.Reverse()));

    public static TensorCollective Sum(int elements, int participants, int owner = 0)
    {
        CheckGroup(participants, owner);
        var full = TensorRegion.Dense(elements);
        return new(Exchange.Sum, participants, Enumerable.Range(0, participants)
            .Select(rank => new TensorMovement(rank, owner, full, full)));
    }

    /// <summary>Assemble on one rank. The adjoint splits its gradient back to each owner.</summary>
    public static TensorCollective Concatenate(ReadOnlySpan<int> shape, int axis, ReadOnlySpan<int> widths,
        int owner = 0) => Assemble(shape, axis, widths, owner);

    /// <summary>All-gather on every rank. Its adjoint sums the incoming gradients and
    /// leaves each owner with only its interval of the result (reduce-scatter).</summary>
    public static TensorCollective Gather(ReadOnlySpan<int> shape, int axis, ReadOnlySpan<int> widths) =>
        Assemble(shape, axis, widths, null);

    private static TensorCollective Assemble(ReadOnlySpan<int> shape, int axis, ReadOnlySpan<int> widths, int? owner)
    {
        CheckGroup(widths.Length, owner ?? 0);
        int ranks = widths.Length;
        var shards = new Layout(shape, axis, widths);
        var moves = new List<TensorMovement>();
        int from = owner ?? 0, end = owner + 1 ?? ranks;
        for (int sender = 0; sender < ranks; ++sender)
        {
            var region = shards.Region(sender);
            var input = TensorRegion.Dense(region.Elements);
            for (int target = from; target < end; ++target)
                moves.Add(new(sender, target, input, region));
        }
        return new(owner.HasValue ? Exchange.Concatenate : Exchange.Gather, ranks, moves);
    }

    private static void CheckGroup(int count, int owner)
    {
        if (count is < 1 or > MaximumParticipants || (uint)owner >= (uint)count)
            throw new InvalidDataException("Invalid tensor participants.");
    }
}
