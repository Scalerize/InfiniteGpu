namespace InfiniteGPU.Compute.Planning;

public sealed partial record PipelineNetwork
{
    // The feature route may end with the original normalization or stop at the
    // last encoder unit. Only the former overlaps a classifier's final interval.
    internal int? RemovedImageHead { get; init; }

    internal PipelineNetwork? ImageFeatures()
    {
        PipelineNetwork? features = this switch
        {
            { AxialImage: { Classifier: not null } image } =>
                this with { AxialImage = image with { Classifier = null } },
            { PatchImage: { Classes: > 0 } patch } =>
                this with { PatchImage = patch with
                {
                    Classes = 0,
                    Stack = patch.Stack is { TwinHeads: true } stack ? stack with { TwinHeads = false } : patch.Stack
                } },
            { Windows: { Image: { Classes: > 0 } image } grid } =>
                this with { Windows = grid with { Image = image with { Classes = 0 } } },
            { DepthwiseImage: { Classes: > 0 } image } =>
                this with { DepthwiseImage = image with { Classes = 0 } },
            { ResidualImage: { Classes: > 0 } image } =>
                this with { ResidualImage = image with { Classes = 0 } },
            { Mobile: { } image } when image.Classes > 0 || image.Mask != null =>
                this with { Mobile = image with { Classes = 0, OmitHead = image.PoolFirst || image.Mask != null } },
            _ => null
        };
        if (features == null) return null;
        int blocks = features.PatchImage?.Blocks ?? features.Blocks;
        return features with { RemovedImageHead = Blocks - 1, Layers = Math.Max(0, blocks - 2) };
    }
}
