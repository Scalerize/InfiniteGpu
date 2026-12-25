using System.Buffers;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>Keep short results inline. Spool longer arrays to the lease's private output file.</summary>
internal sealed class FeatureMatrixOutput : IDisposable
{
    private readonly ArrayBufferWriter<byte> _buffer = new(FeatureMatrixFile.ChunkBytes);
    private readonly Utf8JsonWriter _writer;
    private readonly string _path;
    private readonly int _width;
    private readonly long _limit;
    private readonly CancellationToken _ct;
    private FileStream? _file;
    private bool _written, _complete;
    private long _nextDrain = FeatureMatrixFile.ChunkBytes;

    internal static FeatureMatrixOutput? Open(StageContext stage, int width) =>
        stage.Last && FeatureMatrixFile.Supports(stage.Task)
            ? new(stage.OutputPath, width, (long)stage.Limits.MaxOutputMiB << 20, stage.Cancellation) : null;

    internal static PipelineReply Write(StageContext stage, Tensor matrix)
    {
        if (matrix.ndim != 2 && !(matrix.ndim == 3 && matrix.size(0) == 1))
            throw new InvalidDataException("Invalid feature matrix shape.");
        int width = checked((int)matrix.size(-1));
        if (FeatureMatrixFile.AlwaysInline(matrix.numel()))
            return PipelineReply.Data(Neural.Floats(matrix).Chunk(width));
        using var output = Open(stage, width) ??
            throw new InvalidDataException("Invalid feature matrix destination.");
        output.Add(matrix);
        return output.Complete();
    }

    internal FeatureMatrixOutput(string path, int width, long limit, CancellationToken ct)
    {
        if (width <= 0 || limit <= 0) throw new InvalidDataException("Invalid feature dimensions.");
        _path = path;
        _width = width;
        _limit = limit;
        _ct = ct;
        _writer = new Utf8JsonWriter(_buffer);
        _writer.WriteStartArray();
    }

    internal void Add(Tensor features)
    {
        using var scope = NewDisposeScope();
        var rows = features.ndim == 3 && features.size(0) == 1 ? features.squeeze(0) : features;
        if (rows.ndim != 2 || rows.size(1) != _width) throw new InvalidDataException("Invalid feature width.");
        int tile = Math.Max(1, FeatureMatrixFile.ChunkBytes / sizeof(float) / _width);
        for (long offset = 0; offset < rows.size(0); offset += tile)
        {
            _ct.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            var data = rows.narrow(0, offset, Math.Min(tile, rows.size(0) - offset)).to_type(ScalarType.Float32).contiguous();
            Add(MemoryMarshal.Cast<byte, float>(data.bytes));
        }
    }

    internal void Add(ReadOnlySpan<float> values)
    {
        if (_complete || values.Length % _width != 0) throw new InvalidDataException("Invalid feature rows.");
        for (int offset = 0; offset < values.Length; offset += _width)
        {
            _writer.WriteStartArray();
            for (int i = offset; i < offset + _width; i++)
            {
                if ((i & 1023) == 0)
                {
                    _ct.ThrowIfCancellationRequested();
                    if (_writer.BytesCommitted + _writer.BytesPending >= _nextDrain) Drain();
                }
                if (!float.IsFinite(values[i])) throw new InvalidDataException("Invalid feature.");
                _writer.WriteNumberValue(values[i]);
            }
            _writer.WriteEndArray();
        }
        _written |= !values.IsEmpty;
    }

    private void Drain()
    {
        _ct.ThrowIfCancellationRequested();
        _writer.Flush();
        if (_writer.BytesCommitted > _limit) throw new InvalidDataException("Features exceed MaxOutputMiB.");
        _nextDrain = _writer.BytesCommitted + FeatureMatrixFile.ChunkBytes;
        if (_writer.BytesCommitted + 2 < FeatureMatrixFile.InlineBytes) return;
        _file ??= new FileStream(_path, FileMode.Create, FileAccess.Write, FileShare.None, FeatureMatrixFile.ChunkBytes);
        _file.Write(_buffer.WrittenSpan);
        _buffer.ResetWrittenCount();
    }

    internal PipelineReply Complete()
    {
        if (!_written || _complete) throw new InvalidDataException("Missing features.");
        _writer.WriteEndArray();
        Drain();
        _file?.Flush();
        _ct.ThrowIfCancellationRequested();
        _complete = true;
        return _file == null ? new(Json: JsonElement.Parse(_buffer.WrittenSpan)) : new(Format: "json");
    }

    public void Dispose()
    {
        _writer.Dispose();
        _file?.Dispose();
        if (_file != null && !_complete) File.Delete(_path);
    }
}
