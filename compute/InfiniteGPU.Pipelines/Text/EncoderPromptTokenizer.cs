using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Language.Transformer;
using InfiniteGPU.Pipelines.Runtime;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>Read ordered encoder windows directly from their private IGPA files. Only one
/// chunk crosses the AppContainer boundary at a time, independently of recording duration.</summary>
internal sealed class EncoderPromptTokenizer : IDecoderTokenizer, IDecoderSource, IDisposable
{
    private readonly string _directory;
    private readonly StageDefinition _stage;
    private readonly MediaInput[] _inputs;
    private readonly CheckpointTokenizer _tokenizer;
    private int _encoded, _item, _part, _next;
    private int _window, _rows;
    private long _consumed;
    private Guid _session;
    private FileStream? _file;

    internal EncoderPromptTokenizer(string directory, StageDefinition stage, MediaInput[] inputs)
    {
        MediaInput.Validate(stage, inputs);
        if (!stage.First || stage.Config.CrossAttention == null || stage.Workload.LeaderMediaFileBytes == 0)
            throw new InvalidDataException("A conditional decoder requires encoded inputs.");
        _directory = directory;
        _stage = stage;
        _inputs = inputs;
        _tokenizer = new(directory, directory);
    }

    internal void Attach(DecoderStage stage)
    {
        if (_stage != stage.Definition) throw new InvalidOperationException("Unexpected decoder stage.");
        stage.AttachSource(this);
    }

    public int[] Encode(string text)
    {
        if (_encoded >= _inputs.Length) throw new InvalidDataException("Unexpected conditional prompt.");
        var config = _stage.Config;
        var prefix = config.Generation!.SpeechPrefix(0, config.VocabSize, _stage.Workload.ContextTokens,
            text.Length == 0 ? null : text);
        if (prefix.Length != config.CrossAttention!.PrefixTokens)
            throw new InvalidDataException("Unexpected conditional prefix length.");
        _encoded++;
        return Array.ConvertAll(prefix, value => value ?? -1);
    }

    public string Decode(IEnumerable<int> tokens) => _tokenizer.Decode(tokens.Select(x => (long)x));

    public float[] Read(DecoderRequest request, int rows, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_item >= _encoded || _next != request.Position || rows <= 0 ||
            _session != Guid.Empty && _session != request.Session)
            throw new InvalidDataException("Unexpected encoder session.");
        var input = _inputs[_item];
        var layout = input.Layout;
        if (_session == Guid.Empty)
        {
            _session = request.Session;
            _file ??= Open(input);
            var source = _stage.Config.CrossAttention!;
            var expected = source.Layout(input.Bytes, input.Parts, layout.Width);
            _rows = expected.Rows(_window, source.SourceRows);
            int Read() => ActivationStream.ReadInteger(_file);
            if (Read() != 1 || Read() != 1 || Read() != 3 || Read() != 1 ||
                Read() != _rows || Read() != layout.Width)
                throw new InvalidDataException("Incorrect encoder tensor dimensions.");
        }
        rows = Math.Min(rows, _rows - _next);
        if (rows < 1) throw new InvalidDataException("Encoder window exceeded.");
        var data = new float[checked(rows * layout.Width)];
        _file!.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));
        _next += rows;
        return data;
    }

    private FileStream Open(MediaInput input)
    {
        var path = Path.Combine(_directory, MediaInput.FileName(_item, _part));
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        try
        {
            ActivationStream.ValidateHeader(file, input.Layout.Boundary, input.Bytes - _consumed);
            _ = _stage.Config.CrossAttention!.Windows(file.Length, 1, input.Layout.Width);
            _consumed += file.Length;
            if (_part + 1 == input.Parts && _consumed != input.Bytes)
                throw new InvalidDataException("Mismatched total encoder activation size.");
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public void Release(Guid session)
    {
        if (_session != session) return;
        _session = Guid.Empty;
        if (_next != _rows || _file == null)
        {
            _item = _inputs.Length; // A cancelled or truncated window cannot prime a later request.
            return;
        }
        _next = 0;
        _window++;
        if (_file.Position < _file.Length) return;
        _file.Dispose();
        _file = null;
        if (++_part != _inputs[_item].Parts) return;
        _part = 0;
        _window = 0;
        _consumed = 0;
        _item++;
    }

    public void Dispose()
    {
        _file?.Dispose();
        _tokenizer.Dispose();
    }
}
