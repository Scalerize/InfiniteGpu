using InfiniteGPU.Compute.Models;

namespace InfiniteGPU.Node;

/// <summary>Adapter for the local infer command. AppContainer always receives its normal staged
/// tensors and tokenizer, including split GGUF checkpoints.</summary>
internal sealed class LocalCheckpoint(DecoderConfig config, IWeights weights, string directory,
    DirectoryInfo? temporary = null) : IDisposable
{
    internal DecoderConfig Config { get; } = config;
    internal IWeights Weights { get; } = weights;
    internal string TokenizerDirectory { get; } = directory;

    internal static async Task<LocalCheckpoint> OpenAsync(string path, long memory, CancellationToken ct)
    {
        int limit = (int)Math.Min(int.MaxValue, memory);
        if (!File.Exists(path))
        {
            var weights = new SafeTensorArchive(path, limit);
            var config = DecoderConfig.Read(path, limit, weights);
            if (File.Exists(Path.Combine(path, "tokenizer.json"))) return new(config, weights, path);
            var vocabulary = LocalVocabulary.Build(path, new(MaxMetadataBytes: limit), config.VocabSize, ct);
            return await StageAsync(config, weights, vocabulary, ct);
        }

        var archive = await GgufArchive.OpenAsync(path, limit, ct);
        return await StageAsync(archive.Config, archive, GgufVocabulary.Build(archive.Metadata, limit, ct), ct);
    }

    private static async Task<LocalCheckpoint> StageAsync(DecoderConfig config, IWeights weights, byte[] payload,
        CancellationToken ct)
    {
        var temp = Directory.CreateTempSubdirectory("igpu-vocabulary-");
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(temp.FullName, "tokenizer.json"), payload, ct);
            return new(config, weights, temp.FullName, temp);
        }
        catch
        {
            temp.Delete(true);
            throw;
        }
    }

    public void Dispose() => temporary?.Delete(true);
}
