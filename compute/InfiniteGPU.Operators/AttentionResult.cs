namespace InfiniteGPU.Compute.Operators;

/// <summary>Layout of a dense attention call and its saved normalizers.</summary>
public enum AttentionResultLayoutKind { HeadMajor, SequenceMajor, HeadMajorColumn }

/// <summary>One projection of context and log-sum-exp, or of the input and additive-bias gradients.</summary>
public sealed record AttentionResult : PortableOperation
{
    public Attention Layer { get; }
    public bool Backward { get; }
    public int Projection { get; }
    public AttentionResultLayoutKind Layout { get; }
    public bool SequenceMajor => Layout == AttentionResultLayoutKind.SequenceMajor;
    public bool Column => Layout == AttentionResultLayoutKind.HeadMajorColumn;
    public int Ports => Backward ? Layer.Masked ? 4 : 3 : 2;

    public AttentionResult(Attention layer, int projection, bool backward = false,
        AttentionResultLayoutKind layout = AttentionResultLayoutKind.HeadMajor) : base(OperationKind.Attention)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.QueryHeads != null || layer.HasPast || layer.ReturnWeights || layer.PadShortMask ||
            layer.SoftCap != 0 || layer.Masked && layer.Causal)
            throw new NotSupportedException("Attention training requires explicit heads without a cache.");
        if (!Enum.IsDefined(layout)) throw new ArgumentOutOfRangeException(nameof(layout));
        (Layer, Projection, Backward, Layout) = (layer, projection, backward, layout);
        if ((uint)projection >= Ports) throw new ArgumentOutOfRangeException(nameof(projection));
    }

    public override bool Accepts(int inputs) => Layer.Accepts(inputs - (Backward ? 3 : 0));
}
