using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>Index projected frames by file offset, then read only rows overlapping the current prefill chunk.</summary>
internal sealed class ProjectedMedia(string directory, int row, MediaInput input, int context) : IDisposable
{
    private FileStream? _file;
    private int _part = -1;
    private int _frame;
    private MediaSpan[] _spans = [];

    internal RotaryGridMap Coordinates() => MediaPromptTokens.Coordinates(_spans, input.Layout.Merge);

    internal MediaSpan[] Index(CancellationToken ct)
    {
        var layout = input.Layout;
        bool axialVideo = layout.Kind == MediaKind.GatedVideo;
        bool flexible = axialVideo || layout.VariableGrid;
        bool grid = flexible || layout.Kind is MediaKind.Image or MediaKind.Video;
        long remaining = input.Bytes;
        int available = context, index = 0, timestamp = -1;
        for (int part = 0; part < input.Parts; part++)
        {
            using var stream = Open(part);
            ActivationStream.ValidateHeader(stream, layout.Boundary, remaining);
            remaining -= stream.Length;
            while (stream.Position < stream.Length)
            {
                ct.ThrowIfCancellationRequested();
                int Read() => ActivationStream.ReadInteger(stream);
                if (Read() != (grid ? 2 : 1) || Read() != 1 || Read() != 2)
                    throw new InvalidDataException("Expected a dense FP32 media activation.");
                int rows = Read();
                if (rows < 1 || rows > available ||
                    layout.FixedRows > 0 && (flexible ? rows > layout.FixedRows : rows != layout.FixedRows) ||
                    Read() != layout.Width)
                    throw new InvalidDataException("Invalid projected row dimensions.");
                available -= rows;
                long offset = stream.Position;
                long size = checked((long)rows * layout.Width * sizeof(float));
                if (size > stream.Length - offset) throw new InvalidDataException("Truncated projected features.");
                stream.Position += size;
                int count = layout.Kind == MediaKind.Patches ? layout.Frames : 1;
                HybridVisionGrid frame = default;
                if (grid)
                {
                    if (Read() != 3 || Read() != 1)
                        throw new InvalidDataException("Expected grid dimensions.");
                    int dimensions = Read();
                    if (dimensions is not (5 or 7))
                        throw new InvalidDataException("Expected a packed vision grid.");
                    if (dimensions == 7 && layout.Tiling == null)
                        throw new InvalidDataException("Unexpected tiled input.");
                    frame = new(Read(), Read(), Read(), Read(), Read(),
                        dimensions == 7 ? Read() : 0, dimensions == 7 ? Read() : 0);
                    frame.Validate();
                    if (frame.Index != index || frame.Count > context || frame.Tenths < timestamp ||
                        (frame.Tenths >= 0) != (axialVideo || layout.Kind == MediaKind.Video) ||
                        axialVideo && frame.Count > layout.Frames || layout.VariableGrid && frame.Count != 1 ||
                        frame.Height % layout.Merge != 0 || frame.Width % layout.Merge != 0 ||
                        frame.Rows / layout.Merge / layout.Merge != rows)
                        throw new InvalidDataException("Unexpected vision grid or timeline.");
                    count = frame.Count;
                    timestamp = frame.Tenths;
                }
                if (index == 0)
                {
                    // Bound the index by both the context and the file payload before accepting Count.
                    long minimum = (grid ? 13L : 5L) * sizeof(int) + (long)layout.Width * sizeof(float);
                    if (count < input.Parts || count - 1 > available || count > input.Bytes / minimum)
                        throw new InvalidDataException("Invalid projected frame count.");
                    _spans = new MediaSpan[count];
                }
                if (index >= count || _spans.Length != count)
                    throw new InvalidDataException("Inconsistent projected frame count.");
                _spans[index++] = new(rows, timestamp, offset, part, TileRows: frame.TileRows,
                    TileColumns: frame.TileColumns, Height: frame.Height, Width: frame.Width);
            }
        }
        if (index == 0 || index != _spans.Length || remaining != 0)
            throw new InvalidDataException("Incomplete media projection.");
        return _spans;
    }

    internal void Copy(int position, ReadOnlySpan<int> tokens, Tensor destination, CancellationToken ct)
    {
        int end = checked(position + tokens.Length);
        int cursor = position;
        while (_frame < _spans.Length && _spans[_frame].Start < end)
        {
            var frame = _spans[_frame];
            int left = Math.Max(position, frame.Start), right = Math.Min(end, frame.Start + frame.Rows);
            CheckText(tokens[(cursor - position)..(left - position)]);
            if (right <= left || tokens[(left - position)..(right - position)].ContainsAnyExcept(input.Layout.Token))
                throw new InvalidDataException("Projected rows do not match prompt tokens.");
            ct.ThrowIfCancellationRequested();
            if (_part != frame.Part)
            {
                _file?.Dispose();
                _file = Open(frame.Part);
                _part = frame.Part;
            }
            _file!.Position = checked(frame.Offset + (long)(left - frame.Start) * input.Layout.Width * sizeof(float));
            using var slice = destination.narrow(0, left - position, right - left);
            if (slice.is_cpu() && slice.dtype == ScalarType.Float32 && slice.is_contiguous())
                Read(_file, slice.bytes);
            else
            {
                using var buffer = empty([right - left, input.Layout.Width], ScalarType.Float32, device: CPU);
                Read(_file, buffer.bytes);
                slice.copy_(buffer);
            }
            cursor = right;
            if (right < frame.Start + frame.Rows) return;
            _frame++;
            if (_frame == _spans.Length || _spans[_frame].Part != _part) CloseFile();
        }
        CheckText(tokens[(cursor - position)..]);
    }

    private void CheckText(ReadOnlySpan<int> tokens)
    {
        foreach (int token in tokens)
            if (input.Layout.Reserved(token)) throw new InvalidDataException("Unexpected media placeholder.");
    }

    private FileStream Open(int part)
    {
        string path = Path.Combine(directory, MediaInput.FileName(row, part));
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("Unexpected media file redirection.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.RandomAccess);
    }

    private static void Read(FileStream stream, Span<byte> bytes)
    {
        stream.ReadExactly(bytes);
        foreach (float value in MemoryMarshal.Cast<byte, float>(bytes))
            if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite projected row.");
    }

    public void Dispose() => CloseFile();

    private void CloseFile()
    {
        _file?.Dispose();
        _file = null;
        _part = -1;
    }
}
