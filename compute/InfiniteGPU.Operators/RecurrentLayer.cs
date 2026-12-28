namespace InfiniteGPU.Compute.Operators;

public enum RecurrentDirection { Forward, Reverse, Bidirectional }
public enum RecurrentOutput { Sequence, Hidden, Cell }
public enum RecurrentLayout { Grouped, Stacked, Cell, Packed }

/// <summary>Optional ports following X, W and R, in their logical order.</summary>
public readonly record struct RecurrentPorts(bool Bias, bool Lengths, bool Hidden, bool Cell, bool Peepholes)
{
    public int Count => (Bias ? 1 : 0) + (Lengths ? 1 : 0) + (Hidden ? 1 : 0) + (Cell ? 1 : 0) + (Peepholes ? 1 : 0);
}

/// <summary>
/// Grouped weights have a leading direction axis, one combined bias and IOFC or ZRH gates.
/// Stacked, single-step and packed calls place state first, then one set of IFCO or RZH
/// matrices and separate input/recurrent biases per layer and direction.
/// </summary>
public sealed record RecurrentLayer : PortableOperation
{
    public RecurrentLayout Layout { get; }
    public RecurrentPorts Ports { get; }
    public RecurrentDirection Direction { get; }
    public RecurrentOutput Output { get; private init; }
    public bool BatchFirst { get; }
    public bool Relu { get; }
    public bool LinearBeforeReset { get; }
    /// <summary>Round the FP32 matrix entries (only) through binary16 before the affine products.</summary>
    public bool HalfWeights { get; }
    public bool CoupleInputForget { get; }
    public float? Clip { get; }
    public int Layers { get; }
    public int HiddenSize { get; }
    public int Directions => Direction == RecurrentDirection.Bidirectional ? 2 : 1;
    public int Gates => GateCount(Kind);
    public int States => Kind == OperationKind.LSTM ? 2 : 1;
    public int Matrices => Ports.Bias ? 4 : 2;
    public int LengthInput => !Ports.Lengths ? -1 : Layout == RecurrentLayout.Packed ? 1 : Ports.Bias ? 4 : 3;

    public static bool Supports(OperationKind kind) => kind is OperationKind.RNN or OperationKind.GRU or OperationKind.LSTM;

    public static int GateCount(OperationKind kind) => kind switch
    {
        OperationKind.RNN => 1,
        OperationKind.GRU => 3,
        OperationKind.LSTM => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public RecurrentLayer(OperationKind kind, int hiddenSize, RecurrentPorts ports = default,
        RecurrentDirection direction = RecurrentDirection.Forward, bool batchFirst = false,
        RecurrentOutput output = RecurrentOutput.Sequence, RecurrentLayout layout = RecurrentLayout.Grouped,
        int layers = 1, bool relu = false, bool linearBeforeReset = false, bool coupleInputForget = false,
        float? clip = null, bool halfWeights = false)
        : base(kind)
    {
        if (!Supports(kind) || !Enum.IsDefined(direction) || !Enum.IsDefined(output) || !Enum.IsDefined(layout) ||
            hiddenSize < 1 || hiddenSize > int.MaxValue / (2 * GateCount(kind)) || layers is < 1 or > 32 ||
            relu && kind != OperationKind.RNN || linearBeforeReset && kind != OperationKind.GRU ||
            (ports.Peepholes || ports.Cell || coupleInputForget || output == RecurrentOutput.Cell) && kind != OperationKind.LSTM ||
            clip is { } limit && (!float.IsFinite(limit) || limit <= 0))
            throw new ArgumentException("Incompatible recurrent layer attributes.");
        if (layout == RecurrentLayout.Grouped ? layers != 1 :
            !ports.Hidden || ports.Cell != (kind == OperationKind.LSTM) || ports.Peepholes ||
            ports.Lengths != (layout == RecurrentLayout.Packed) || direction == RecurrentDirection.Reverse ||
            layout == RecurrentLayout.Packed && batchFirst ||
            layout == RecurrentLayout.Cell && (direction != RecurrentDirection.Forward || layers != 1 ||
                batchFirst || output == RecurrentOutput.Sequence))
            throw new ArgumentException("Incompatible state or parameter layout.");
        if (halfWeights && (layout is not (RecurrentLayout.Stacked or RecurrentLayout.Packed) ||
            kind is not (OperationKind.GRU or OperationKind.LSTM) || !ports.Bias ||
            linearBeforeReset != (kind == OperationKind.GRU) || coupleInputForget || clip.HasValue))
            throw new ArgumentException("Only dense or packed GRU and LSTM matrices can use private FP16 packing.");
        Layout = layout;
        Ports = ports;
        Output = output;
        Direction = direction;
        BatchFirst = batchFirst;
        HiddenSize = hiddenSize;
        Layers = layers;
        Relu = relu;
        LinearBeforeReset = linearBeforeReset;
        HalfWeights = halfWeights;
        CoupleInputForget = coupleInputForget;
        Clip = clip;
    }

    public override bool Accepts(int inputs) => inputs == (Layout == RecurrentLayout.Grouped
        ? 3 + Ports.Count
        : 1 + (Ports.Lengths ? 1 : 0) + States + Layers * Directions * Matrices);

    public RecurrentLayer Select(RecurrentOutput output) =>
        !Enum.IsDefined(output) || output == RecurrentOutput.Cell && Kind != OperationKind.LSTM ||
        output == RecurrentOutput.Sequence && Layout == RecurrentLayout.Cell
            ? throw new ArgumentOutOfRangeException(nameof(output)) : this with { Output = output };
}

/// <summary>State and time geometry shared by shape admission and the executable program.</summary>
public readonly record struct RecurrentGeometry(long Frames, long Batch, long Features, long Hidden, long Directions)
{
    public static RecurrentGeometry Grouped(OperationKind kind, long hidden, long directions, bool batchFirst,
        ReadOnlySpan<long> input, ReadOnlySpan<long> weights, ReadOnlySpan<long> recurrent)
    {
        long rows = checked(hidden * RecurrentLayer.GateCount(kind));
        if (hidden < 1 || directions is < 1 or > 2 || input.Length != 3 ||
            !weights.SequenceEqual([directions, rows, input[2]]) ||
            !recurrent.SequenceEqual([directions, rows, hidden]))
            throw new InvalidDataException("Incompatible recurrent weights.");
        return new(input[batchFirst ? 1 : 0], input[batchFirst ? 0 : 1], input[2], hidden, directions);
    }

    public long[] GroupedState(bool batchFirst) =>
        batchFirst ? [Batch, Directions, Hidden] : [Directions, Batch, Hidden];

    public long[] GroupedSequence(bool batchFirst) =>
        batchFirst ? [Batch, Frames, Directions, Hidden] : [Frames, Directions, Batch, Hidden];
}
