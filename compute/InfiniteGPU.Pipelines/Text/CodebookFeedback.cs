using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Speech;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>One isolated decoder leader owns the frame history, depth operator and recurrent inputs.</summary>
internal sealed class CodebookFeedback : IDecoderTokenizer, IDecoderFeedback, IDisposable
{
    private readonly string _directory;
    private readonly StageDefinition _stage;
    private readonly HybridFeedbackGeometry _head;
    private readonly CheckpointTokenizer _tokenizer;
    private readonly ICodebookWeights _weights;
    private readonly List<int> _prompts = [];
    private readonly List<int[]> _frames = [];
    private HybridCodeGenerator? _generator;
    private Guid _session;
    private int _row;
    private bool _ended;

    internal CodebookFeedback(DecoderStage stage, string directory)
    {
        _directory = directory;
        _stage = stage.Definition;
        _head = _stage.Config.Hybrid?.Feedback ?? throw new InvalidDataException("Missing codebook geometry.");
        _tokenizer = new(directory, directory);
        try
        {
            HybridInference.SpeechMarker(_tokenizer, _head.StartToken, _head.Markers.AudioStartToken);
            _weights = stage.AttachFeedback(this);
        }
        catch { _tokenizer.Dispose(); throw; }
    }

    public int[] Encode(string text)
    {
        var config = _stage.Config;
        var layout = new MediaLayout(MediaKind.Text, 0, config.HiddenSize, _stage.Workload.ContextTokens, _head.Bos,
            _head.ImageToken, _head.VideoToken, _head.AudioToken, 1, 0, _head.Markers);
        var ids = MediaPromptTokens.Encode(_tokenizer, layout, text, config.VocabSize, [], _head.StartToken);
        _prompts.Add(ids.Length);
        return ids;
    }

    public string Decode(IEnumerable<int> tokens) => throw new InvalidOperationException("Expected a codebook output.");

    public Tensor? Input(DecoderRequest request, CancellationToken ct)
    {
        if (_session == Guid.Empty)
        {
            if (_row >= _prompts.Count || request.Position != 0) throw new InvalidDataException("Unexpected codebook session.");
            // Each request has an independent sampling sequence, including when a batch is repartitioned.
            _generator = new(_weights, _head.Codes, new Random(0), _head.Prefix, _head.Sampling, ct);
            _session = request.Session;
        }
        if (_session != request.Session || _ended) throw new InvalidDataException("Out-of-order feedback session.");
        int length = _prompts[_row];
        if (request.Position < length)
        {
            int end = checked(request.Position + request.Tokens!.Length);
            if (end > length || end == length && request.Tokens[^1] != _head.StartToken)
                throw new InvalidDataException("Invalid codebook prompt boundary.");
            return null;
        }
        if (_frames.Count == 0 || request.Position != length + _frames.Count - 1 ||
            request.Tokens is not [var id] || id != _head.StartToken)
            throw new InvalidDataException("Invalid codebook feedback position.");
        return _generator!.Embed(_frames[^1]);
    }

    public int Project(DecoderRequest request, Tensor hidden, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_session != request.Session || _ended || request.Position != _prompts[_row] + _frames.Count ||
            _frames.Count >= _stage.Workload.Frames)
            throw new InvalidDataException("Unexpected codebook prediction.");
        var codes = _generator!.Predict(hidden, _frames);
        if (codes.Contains(_head.Codes.Eos))
        {
            if (_frames.Count == 0) throw new InvalidDataException("No codebook frames were produced.");
            _ended = true;
            return _head.Codes.Eos;
        }
        _frames.Add(codes);
        return codes[0];
    }

    public void Release(Guid session)
    {
        if (_session != session) return;
        if (_frames.Count > 0)
            ActivationStream.WriteCodes(Path.Combine(_directory, CodebookReceipt.FileName(_row)), _frames, _head.Codes.Codebooks);
        _frames.Clear();
        _generator = null;
        _ended = false;
        _session = Guid.Empty;
        _row++;
    }

    public void Dispose() => _tokenizer.Dispose();
}
