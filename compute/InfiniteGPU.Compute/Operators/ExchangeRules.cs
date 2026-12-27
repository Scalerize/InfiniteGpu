namespace InfiniteGPU.Compute.Operators;

public static class ExchangeRules
{
    /// <summary>Transpose of a linear exchange, under the sum of the local inner products.
    /// Gather distributes the concatenation to all peers. Concatenate has one owner.
    /// For an axis change the transpose also reverses the order of the layouts.</summary>
    public static Exchange Adjoint(this Exchange exchange) => exchange switch
    {
        Exchange.None => Exchange.None,
        Exchange.Split => Exchange.Concatenate,
        Exchange.Concatenate => Exchange.Split,
        Exchange.Sum => Exchange.Broadcast,
        Exchange.Broadcast => Exchange.Sum,
        Exchange.Gather => Exchange.ReduceScatter,
        Exchange.ReduceScatter => Exchange.Gather,
        Exchange.AllToAll => Exchange.AllToAll,
        _ => throw new ArgumentOutOfRangeException(nameof(exchange))
    };
}
