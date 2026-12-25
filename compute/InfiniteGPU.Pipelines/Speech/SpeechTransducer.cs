using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Text;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

internal sealed record TransducerConfiguration(ConformerConfiguration EncoderConfig, int VocabSize = 0,
    int BlankTokenId = -1, int DecoderHiddenSize = 0, int NumDecoderLayers = 0, int[]? Durations = null,
    string HiddenAct = "relu", int MaxSymbolsPerStep = 10);

/// <summary>Ordered reduction for CTC, recurrent transducers and duration-aware transducers.</summary>
internal sealed class SpeechTransducer
{
    private readonly StageContext _stage;
    private readonly ModelWeights _weights;
    private readonly TransducerConfiguration _config;
    private readonly List<long> _ids = [];
    private readonly Tensor? _hidden, _cell, _prediction;
    private readonly CtcProjection? _ctc;
    private long _skip;

    internal SpeechTransducer(StageContext stage, TransducerConfiguration config)
    {
        _stage = stage;
        _weights = stage.Weights;
        _config = config;
        if ((uint)config.BlankTokenId >= config.VocabSize || config.MaxSymbolsPerStep < 1)
            throw new InvalidDataException("Invalid transducer output settings.");
        if (_weights.Has("ctc_head.weight"))
        {
            _ctc = new(_weights, "ctc_head", config.BlankTokenId, _ids, stage.Cancellation);
            return;
        }
        _hidden = zeros(config.NumDecoderLayers, 1, config.DecoderHiddenSize);
        _cell = zeros_like(_hidden);
        _prediction = empty(1, config.DecoderHiddenSize);
        Predict(config.BlankTokenId);
    }

    private void Predict(int token)
    {
        using var scope = NewDisposeScope();
        var x = _weights["decoder.embedding.weight"].narrow(0, token, 1);
        for (int layer = 0; layer < _config.NumDecoderLayers; ++layer)
        {
            var h = _hidden!.select(0, layer);
            var c = _cell!.select(0, layer);
            RecurrentCell.Lstm(_weights, "decoder.lstm.", layer, x, h, c);
            x = h;
        }
        _prediction!.copy_(_weights.Linear(x, "decoder.decoder_projector"));
    }

    internal void Consume(Tensor sequence)
    {
        using var scope = NewDisposeScope();
        if (_ctc != null)
        {
            _ctc.Consume(sequence);
            return;
        }
        var encoded = _weights.Linear(sequence, "encoder_projector").squeeze(0);
        int emissions = 0;
        long frame = _skip;
        while (frame < encoded.size(0))
        {
            _stage.Cancellation.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            var joint = Neural.Activate(encoded.narrow(0, frame, 1) + _prediction!, _config.HiddenAct);
            var scores = _weights.Linear(joint, "joint.head");
            int vocab = _config.VocabSize;
            int id = checked((int)scores.narrow(1, 0, vocab).argmax().item<long>());
            int advance = _config.Durations is { Length: > 0 } durations
                ? durations[scores.narrow(1, vocab, durations.Length).argmax().item<long>()] : 0;
            if (id == _config.BlankTokenId) advance = Math.Max(1, advance);
            else
            {
                _ids.Add(id);
                Predict(id);
                if (++emissions >= _config.MaxSymbolsPerStep) advance = Math.Max(1, advance);
            }
            if (advance > 0) emissions = 0;
            frame += advance;
        }
        _skip = frame - encoded.size(0);
    }

    internal PipelineReply Result()
    {
        using var tokenizer = new CheckpointTokenizer(_stage.Model, _stage.Directory);
        return new(Text: tokenizer.Decode(_ids).Trim(), OutputUnits: _ids.Count);
    }
}
