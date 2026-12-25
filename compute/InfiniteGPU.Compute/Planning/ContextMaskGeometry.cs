namespace InfiniteGPU.Compute.Planning;

/// <summary>A dense classification head merging a global feature vector with
/// a pointwise feature map at the final convolution resolution.</summary>
public sealed record ContextMaskGeometry(int Global, int Local, int Hidden, int Labels)
{
    internal void Validate()
    {
        if (Global < 1 || Local < 1 || Hidden < 1 || Labels < 1 || Global > int.MaxValue - Local)
            throw new InvalidDataException("Invalid semantic feature merge.");
    }

    internal long Workspace(ImageFeatureShape input, int tile, int imagePixels)
    {
        if (tile <= 0) throw new ArgumentOutOfRangeException(nameof(tile));
        checked
        {
            long rows = Math.Min(input.Rows, tile);
            long output = (long)input.Rows * Labels;
            long fixedElements = input.Elements + output + 3L * Global + input.Channels;
            long expansion = 4L * rows * (Local + (long)Hidden) + rows * Labels + (long)Local * Hidden;
            long render = 24L * imagePixels;
            return fixedElements * sizeof(float) + Math.Max(expansion * sizeof(float), render);
        }
    }
}
