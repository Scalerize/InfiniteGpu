using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

/// <summary>A sequence of tensor references. Moving a reference never reads or copies the tensor payload.</summary>
public sealed class TensorSequence<T> where T : notnull
{
    public const int Limit = 1024;
    public ImmutableArray<T> Items { get; }
    public int Count => Items.Length;

    public TensorSequence(ImmutableArray<T> items)
    {
        if (items.IsDefault || items.Length > Limit || items.Any(static item => item is null))
            throw new InvalidDataException("Invalid tensor sequence.");
        Items = items;
    }

    private int Index(long position, bool insert)
    {
        if (position < -Count || position > Count || !insert && position == Count)
            throw new InvalidDataException("Tensor sequence position out of range.");
        return position < 0 ? Count + (int)position : (int)position;
    }

    public T At(long position) => Items[Index(position, false)];

    public TensorSequence<T> Insert(T value, long? position = null)
    {
        if (Count >= Limit) throw new InvalidDataException("Tensor sequence exceeds the program limit.");
        return new(Items.Insert(Index(position ?? Count, true), value));
    }

    public TensorSequence<T> Erase(long position = -1) => new(Items.RemoveAt(Index(position, false)));
}
