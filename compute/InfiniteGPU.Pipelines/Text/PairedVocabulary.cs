using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Text;

internal static class PairedVocabulary
{
    private sealed record Dimensions(int VocabSize);

    internal static PairedTextSource? Open(StageContext stage)
    {
        if (!File.Exists(Path.Combine(stage.Model, PairedSentencePiece.Source))) return null;
        int limit = checked(stage.Limits.MaxMetadataMiB * 1024 * 1024);
        int remaining = limit;
        var rows = Configuration.Read<Dimensions>(stage.Model).VocabSize;
        var source = PairedSentencePiece.Encoder(Read(PairedSentencePiece.Source), Read(PairedSentencePiece.Vocabulary),
            rows, limit, stage.Cancellation);
        return new(source, stage.Directory);

        byte[] Read(string name)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(Path.Combine(stage.Model, name));
            if (stream.Length < 1 || stream.Length > remaining)
                throw new InvalidDataException("Invalid paired tokenizer metadata size.");
            remaining -= (int)stream.Length;
            var bytes = GC.AllocateUninitializedArray<byte>((int)stream.Length);
            stream.ReadExactly(bytes);
            return bytes;
        }
    }
}
