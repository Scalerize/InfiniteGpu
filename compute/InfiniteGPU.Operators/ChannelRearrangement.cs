namespace InfiniteGPU.Compute.Operators;

/// <summary>In DCR the spatial offset precedes the channel index. In CRD it follows it.</summary>
public enum BlockOrder { Dcr, Crd }

public sealed record ChannelRearrangement : PortableOperation
{
    public long Factor { get; }
    public BlockOrder Order { get; }

    public ChannelRearrangement(OperationKind kind, long factor, BlockOrder order = BlockOrder.Dcr) : base(kind)
    {
        if (kind is not (OperationKind.DepthToSpace or OperationKind.SpaceToDepth or OperationKind.ChannelShuffle))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (factor is < 1 or > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(factor));
        if (!Enum.IsDefined(order) || kind == OperationKind.ChannelShuffle && order != BlockOrder.Dcr)
            throw new ArgumentOutOfRangeException(nameof(order));
        Factor = factor;
        Order = order;
    }

    public override bool Accepts(int inputs) => inputs == 1;

    public long[] OutputShape(ReadOnlySpan<long> input)
    {
        if (input.Length < 3) throw new InvalidDataException("A channel axis and spatial coordinates are required.");
        var result = input.ToArray();
        if (Kind == OperationKind.ChannelShuffle)
        {
            if (input[1] % Factor != 0) throw new InvalidDataException("Channel groups must divide the channel axis.");
            return result;
        }
        long area = Factor * Factor;
        if (Kind == OperationKind.DepthToSpace)
        {
            if (input[^3] % area != 0) throw new InvalidDataException("Spatial block must divide the channel axis.");
            result[^3] /= area;
            result[^2] = checked(input[^2] * Factor);
            result[^1] = checked(input[^1] * Factor);
        }
        else
        {
            if (input[^2] % Factor != 0 || input[^1] % Factor != 0)
                throw new InvalidDataException("Spatial block must tile both spatial axes.");
            result[^3] = checked(input[^3] * area);
            result[^2] /= Factor;
            result[^1] /= Factor;
        }
        return result;
    }
}
