using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>Tokenize an ordered batch, retaining at most one frame index and one open projection file.</summary>
internal sealed class ProjectedPromptTokenizer : IDecoderTokenizer, IDecoderMedia, IDisposable
{
    private readonly string _directory;
    private readonly StageDefinition _definition;
    private readonly MediaInput[] _inputs;
    private readonly CheckpointTokenizer _tokenizer;
    private readonly int[] _lengths;
    private readonly CancellationToken _cancellation;
    private int _encoded;
    private int _row;
    private Guid _session;
    private ProjectedMedia? _active;

    internal ProjectedPromptTokenizer(string directory, StageDefinition definition, MediaInput[] inputs,
        CancellationToken ct = default)
    {
        MediaInput.Validate(definition, inputs);
        _directory = directory;
        _definition = definition;
        _inputs = inputs;
        _lengths = new int[inputs.Length];
        _cancellation = ct;
        _tokenizer = new(directory, directory);
    }

    internal void Attach(DecoderStage stage)
    {
        if (_definition != stage.Definition) throw new InvalidOperationException("Unexpected decoder stage.");
        stage.AttachMedia(this);
    }

    public int[] Encode(string text)
    {
        if (_encoded >= _inputs.Length) throw new InvalidOperationException("Unexpected media prompt.");
        if (_inputs[_encoded].Parts == 0)
        {
            var ids = _tokenizer.TextIds(text, _definition.Config.Gated?.BosTokenId);
            _lengths[_encoded++] = ids.Length;
            return ids;
        }
        var (media, tokens) = Read(_encoded, text, _cancellation);
        _lengths[_encoded++] = tokens.Length;
        if (_inputs.Length == 1) _active = media;
        else media.Dispose();
        return tokens;
    }

    private (ProjectedMedia Media, int[] Tokens) Read(int row, string text, CancellationToken ct)
    {
        int context = _definition.Workload.ContextTokens;
        var media = new ProjectedMedia(_directory, row, _inputs[row], context);
        var spans = media.Index(ct);
        var layout = _inputs[row].Layout with { Positions = context };
        var tokens = MediaPromptTokens.Encode(_tokenizer, layout, text, _definition.Config.VocabSize, spans);
        return (media, tokens);
    }

    public string Decode(IEnumerable<int> tokens) => _tokenizer.Decode(tokens.Select(x => (long)x));

    public RotaryGridMap? Coordinates => _definition.Config.Axes == null ? null :
        _active?.Coordinates() ?? (_row < _encoded && _inputs[_row].Parts == 0 ? RotaryGridMap.Text : null);

    public void Apply(DecoderRequest request, Tensor input, CancellationToken ct)
    {
        if (_session == Guid.Empty)
        {
            if (_row >= _encoded || request.Position != 0) throw new InvalidDataException("Unbound media session.");
            // Every media slot precedes user text. Rebuild only this prefix for long batches.
            if (_inputs[_row].Parts != 0) _active ??= Read(_row, "", ct).Media;
            _session = request.Session;
        }
        if (_session != request.Session) throw new InvalidDataException("Out-of-order media session.");
        int length = _lengths[_row];
        if (request.Position >= length) return;
        var tokens = request.Tokens!;
        if (tokens.Length > length - request.Position) throw new InvalidDataException("Mixed prompt and generation rows.");
        _active?.Copy(request.Position, tokens, input, ct);
    }

    public void Release(Guid session)
    {
        if (_session != session) return;
        _active?.Dispose();
        _active = null;
        _session = Guid.Empty;
        _row++;
    }

    public void Dispose()
    {
        _active?.Dispose();
        _tokenizer.Dispose();
    }
}
