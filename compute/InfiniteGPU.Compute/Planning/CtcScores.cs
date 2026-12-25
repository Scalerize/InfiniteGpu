namespace InfiniteGPU.Compute.Planning;

/// <summary>Budget for greedy decoding. Each vocabulary tile competes for one winner per frame.</summary>
public static class CtcScores
{
    private const int Elements = PipelinePlanner.ConversionBufferBytes / sizeof(float);

    public static int Columns(int vocabulary, int width, int frames) =>
        (long)frames * vocabulary <= Elements ? vocabulary : VocabularyTiles.Columns(vocabulary, width, frames);

    internal static long Workspace(int vocabulary, int frames)
    {
        if (vocabulary == 0) return 0;
        // A shorter input can fit a single dense projection even if the longest window is tiled.
        long dense = (long)frames * vocabulary;
        return dense <= Elements ? dense + 2L * frames : Math.Max(Elements, frames) + 6L * frames;
    }
}
