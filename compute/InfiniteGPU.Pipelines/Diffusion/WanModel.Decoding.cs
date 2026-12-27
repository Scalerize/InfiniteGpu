using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Diffusion;

internal sealed partial class WanModel
{
    private int Total => assignment?.Blocks ?? stage.Parameters.Partition?.ValidateStages() ?? 3;

    // Legacy assignments contained three blocks, then one per text layer.
    // The optional component revision adds a second phase before the decoder.
    private bool SplitExperts => assignment?.Boundary.HasValue == true;

    public int DecoderBlocks
    {
        get
        {
            if (Total == 3 || _text == null) return 1;
            int blocks = checked(Total - _text.NumLayers - 2 - (SplitExperts ? 1 : 0));
            if (blocks == 1 || blocks == _codec.Blocks) return blocks;
            throw new InvalidDataException("Incompatible decoder block count.");
        }
    }

    public int LastDenoiseBlock => checked(Total - DecoderBlocks - 1);
    public int DenoiseBlock => LastDenoiseBlock - (SplitExperts ? 1 : 0);
    public Tensor Decode(Tensor latents) => _codec.Decode(latents, LastDenoiseBlock, DecoderBlocks);
}
