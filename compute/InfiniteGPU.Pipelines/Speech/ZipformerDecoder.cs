using System.Text;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Ordered transducer for a grouped convolutional context, optional LSTM and token durations.</summary>
internal sealed class ZipformerDecoder
{
    private readonly ZipformerConfiguration _config;
    private readonly ZipformerGeometry _model;
    private readonly ModelWeights _weights;
    private readonly CancellationToken _cancellation;
    private readonly string[] _tokens;
    private readonly long[] _context;
    private readonly Tensor _prediction;
    private readonly Tensor? _hidden, _cell;
    private readonly StringBuilder _text = new();
    private int _language = -1, _initial, _start, _additional, _emitted;
    private long _skip;
    private float[]? _mask;

    internal ZipformerDecoder(StageContext stage, ZipformerConfiguration configuration)
    {
        _weights = stage.Weights;
        _cancellation = stage.Cancellation;
        _config = configuration;
        _model = configuration.Zipformer;
        _tokens = Configuration.Read<string[]>(stage.Model, "tokens.json");
        if (_model.Vocabulary <= 0 || _tokens.Length < _model.Vocabulary || _tokens.Any(t => t is null))
            throw new InvalidDataException("Missing transducer vocabulary.");
        _context = Enumerable.Repeat((long)_model.Blank, _model.Context).ToArray();
        _prediction = empty(1, _weights["joiner.decoder_proj.weight"].size(0));
        if (_weights.Has("decoder.lstm.weight_hh_l0"))
        {
            _hidden = zeros(1, _weights["decoder.lstm.weight_hh_l0"].size(1));
            _cell = zeros_like(_hidden);
        }
    }

    private void SelectLanguage(int language)
    {
        _language = language;
        int per = _model.TokensPerLanguage;
        _initial = _model.SharedTokens + (_model.FirstBlockAll || language == 0 ? per : 0);
        _start = _model.SharedTokens + language * per;
        _additional = language == 0 ? 0 : per;
        if (_start == _initial)
        {
            _initial += _additional;
            _additional = 0;
        }
        var config = _config.TextConfig;
        string Own(int i) => config.TryGetProperty($"lang.{i}.own", out var item) && item.ValueKind == System.Text.Json.JsonValueKind.String ?
            item.GetString()! : string.Empty;
        var exclude = new HashSet<char>();
        for (int i = 0; i < _model.Languages.Length; ++i)
            if (i != language) exclude.UnionWith(Own(i));
        exclude.ExceptWith(Own(language));
        if (exclude.Count > 0)
        {
            _mask = new float[_initial + _additional];
            for (int i = 0; i < _mask.Length; ++i)
                if (Token(i) != _model.Blank && _tokens[Token(i)].Any(exclude.Contains))
                    _mask[i] = float.NegativeInfinity;
        }
        Predict(_model.Blank);
    }

    private int Token(int index) => index < _initial ? index : _start + index - _initial;

    private Tensor Context(Tensor rows)
    {
        var kernel = _weights["decoder.conv.weight"];
        long groups = kernel.size(0) / kernel.size(1);
        var hidden = nn.functional.conv1d(rows.transpose(0, 1).unsqueeze(0), kernel, groups: groups).relu_();
        var last = hidden.select(2, hidden.size(2) - 1);
        if (!_weights.Has("decoder.conv2_dw.weight")) return last;
        var pooled = nn.functional.conv1d(hidden, _weights["decoder.conv2_dw.weight"],
            _weights["decoder.conv2_dw.bias"], groups: _model.DecoderWidth).squeeze(2);
        var parts = _weights.Linear(pooled, "decoder.conv2_in").chunk(2, -1);
        var update = _weights.Linear(parts[0] * parts[1].silu(), "decoder.conv2_out");
        return last.add_(update.mul_(_weights["decoder.conv2_gate.g"]));
    }

    private void Predict(int token)
    {
        using var scope = NewDisposeScope();
        _context.AsSpan(1).CopyTo(_context);
        _context[^1] = token;
        var rows = _weights["decoder.embedding.weight"].index_select(0, tensor(_context));
        var state = Context(rows);
        if (_hidden is not null)
        {
            var input = rows.narrow(0, _context.Length - 1, 1);
            RecurrentCell.Lstm(_weights, "decoder.lstm.", 0, input, _hidden, _cell!);
            state.add_(_weights.Linear(_hidden, "decoder.lstm_proj").mul_(_weights["decoder.lstm_gate_m.g"]));
        }
        if (_weights.Has("lang_dec.weight")) state.add_(_weights["lang_dec.weight"].select(0, _language));
        _prediction.copy_(_weights.Linear(state, "joiner.decoder_proj"));
    }

    private int Best(Tensor joint, Tensor? mask)
    {
        Tensor Scores(int start, int count) => _weights.Linear(joint,
            _weights["joiner.output_linear.weight"].narrow(0, start, count),
            _weights["joiner.output_linear.bias"].narrow(0, start, count));
        var scores = Scores(0, _initial);
        if (_additional > 0) scores = cat([scores, Scores(_start, _additional)], 1);
        if (mask is not null) scores.add_(mask);
        return Token(checked((int)scores.argmax().item<long>()));
    }

    internal void Consume(Tensor sequence, int language)
    {
        using var scope = NewDisposeScope();
        if (_language == -1) SelectLanguage(language);
        if (_language != language) throw new InvalidDataException("Inconsistent acoustic window language.");
        var mask = _mask is null ? null : tensor(_mask);
        var encoded = _weights.Linear(sequence, "joiner.encoder_proj");
        bool durations = _weights.Has("joiner.duration_linear.weight");
        int emissions = 0;
        long i = _skip;
        while (i < encoded.size(0))
        {
            _cancellation.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            var joint = (encoded.narrow(0, i, 1) + _prediction).tanh();
            int id = Best(joint, mask);
            bool blank = id == _model.Blank;
            int increment = blank ? 1 : 0;
            if (durations)
            {
                var scores = _weights.Linear(joint, "joiner.duration_linear");
                increment += checked((int)scores.narrow(1, increment, scores.size(1) - increment).argmax().item<long>());
            }
            if (!blank)
            {
                string piece = _tokens[id];
                if (!piece.StartsWith('<') || !piece.EndsWith('>')) _text.Append(piece);
                ++_emitted;
                Predict(id);
                if (increment == 0 && ++emissions >= _model.MaxSymbolsPerStep) increment = 1;
            }
            if (increment > 0) emissions = 0;
            i += increment;
        }
        _skip = i - encoded.size(0);
    }

    internal PipelineReply Result() => new(Text: _text.Replace('▁', ' ').ToString().Trim(), OutputUnits: _emitted);
}
