using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed class WaveformHead(StageContext stage, int width, Dictionary<int, string>? labels,
    int padTokenId = 0, bool multiLabel = false, bool pooledFeatures = false) : IDisposable
{
    private readonly List<long> _transcript = [];
    private readonly FeatureMatrixOutput? _vectors = FeatureMatrixOutput.Open(stage, width);
    private double[]? _total;
    private long _positions;
    private CtcProjection? _ctc;

    internal void Add(Tensor frames)
    {
        _positions += frames.size(1);
        switch (stage.Task)
        {
            case "automatic-speech-recognition":
                _ctc ??= new(stage.Weights, "lm_head", padTokenId, _transcript, stage.Cancellation);
                _ctc.Consume(frames);
                break;
            case "audio-classification":
                // A direct frame head is linear. Projecting the feature mean produces the
                // same mean logits without materializing a matrix of per-frame class scores.
                var projected = stage.Weights.Has("projector.weight") ? stage.Weights.Linear(frames, "projector") : frames;
                var values = Neural.Floats(projected.sum([1]));
                _total ??= new double[values.Length];
                for (int j = 0; j < values.Length; j++) _total[j] += values[j];
                break;
            case "audio-feature-extraction":
                _vectors!.Add(pooledFeatures ? frames.mean([1]) : frames);
                break;
            default: throw new NotSupportedException("Unsupported audio output.");
        }
    }

    internal PipelineReply Complete()
    {
        if (_positions == 0) throw new InvalidDataException("Missing audio features.");
        if (_total != null)
        {
            var pooled = tensor(_total.Select(v => (float)(v / _positions)).ToArray());
            var logits = stage.Weights.Linear(pooled, "classifier");
            return AudioScores.Top(logits, labels, multiLabel);
        }
        if (_vectors != null) return _vectors.Complete();
        var symbols = CtcVocabulary.Read(_ctc!.Vocabulary, padTokenId, Read("vocab.json"), Read("tokenizer.json"),
            Read("tokenizer_config.json"), Read("added_tokens.json"), stage.Cancellation);
        return new(Text: symbols.Decode(_transcript));

        byte[]? Read(string name)
        {
            string path = Path.Combine(stage.Model, name);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
    }

    public void Dispose() => _vectors?.Dispose();
}

internal static class AudioScores
{
    internal static PipelineReply Top(Tensor logits, Dictionary<int, string>? labels, bool multiLabel = false)
    {
        var scores = Neural.Floats(multiLabel ? logits.sigmoid() : logits.softmax(-1));
        return Classification.Top(scores, labels);
    }
}
