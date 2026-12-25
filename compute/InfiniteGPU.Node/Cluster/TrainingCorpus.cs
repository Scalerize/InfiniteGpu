using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Language.Transformer;

namespace InfiniteGPU.Node;

/// <summary>Store only token IDs, once. File-backed jobs never materialize the complete dataset in RAM.</summary>
internal sealed class TrainingCorpus : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly ClusterJob _job;
    private readonly FileStream? _file;
    private readonly List<int[]> _windows = [];
    private int _count;
    private long _positions;

    internal TrainingCorpus(ClusterJob job, string root)
    {
        _job = job;
        if (job.DatasetBytes == 0) return;
        var path = Path.Combine(root, $"training-{Guid.NewGuid():N}.tmp");
        if (new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace < job.Workload.LeaderScratchBytes)
            throw new IOException("Insufficient scratch space to stage training tokens.");
        var options = new FileStreamOptions
        {
            Access = FileAccess.ReadWrite, Mode = FileMode.CreateNew, Share = FileShare.None, BufferSize = 131072,
            Options = FileOptions.SequentialScan | FileOptions.DeleteOnClose
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        _file = new FileStream(path, options);
    }

    internal int Steps => _count == 0 ? throw new InvalidDataException("No usable training examples.") :
        checked(_job.Epochs * ((_count - 1) / _job.SequencesPerStep + 1));
    internal long Positions => checked(_positions * _job.Epochs);

    internal void Inline(string text, IDecoderTokenizer tokenizer, CancellationToken ct)
    {
        foreach (var sample in TrainingText.Inline(text, _job.JsonLines))
        {
            ct.ThrowIfCancellationRequested();
            Add(sample, tokenizer);
        }
    }

    internal async Task StreamAsync(Stream source, string digest, IDecoderTokenizer tokenizer, CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] chunk = GC.AllocateUninitializedArray<byte>(65536);
        byte[] line = GC.AllocateUninitializedArray<byte>(TrainingText.RecordBytes + 4);
        long received = 0;
        int filled = 0;
        bool first = true;
        try
        {
            while (true)
            {
                int bytes = await source.ReadAsync(chunk, ct);
                if (bytes == 0) break;
                received = checked(received + bytes);
                if (received > _job.DatasetBytes) throw new InvalidDataException("Dataset exceeds its declared size.");
                sha.AppendData(chunk.AsSpan(0, bytes));
                int position = 0;
                while (position < bytes)
                {
                    ct.ThrowIfCancellationRequested();
                    int relative = chunk.AsSpan(position, bytes - position).IndexOf((byte)'\n');
                    int n = relative < 0 ? bytes - position : relative;
                    if (n > line.Length - filled) throw new InvalidDataException("A dataset line exceeds 128 KiB.");
                    chunk.AsSpan(position, n).CopyTo(line.AsSpan(filled));
                    filled += n;
                    position += n;
                    if (relative < 0) break;
                    FinishLine();
                    position++;
                }
            }
            if (filled > 0) FinishLine();
            if (received != _job.DatasetBytes || !Convert.ToHexString(sha.GetHashAndReset()).Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The dataset has changed. No update was performed.");
            _file!.Flush();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunk);
            CryptographicOperations.ZeroMemory(line);
        }

        void FinishLine()
        {
            var bytes = line.AsSpan(0, filled);
            if (first && bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
            first = false;
            if (bytes.Length > 0 && bytes[^1] == (byte)'\r') bytes = bytes[..^1];
            string text = StrictUtf8.GetString(bytes);
            if (!string.IsNullOrWhiteSpace(text)) Add(TrainingText.ParseLine(text, _job.JsonLines), tokenizer);
            filled = 0;
        }
    }

    private void Add(string text, IDecoderTokenizer tokenizer)
    {
        var ids = tokenizer.Encode(text);
        if (ids.Length < 2) throw new InvalidDataException("Each example needs at least two tokens.");
        var width = _job.Workload.ChunkTokens;
        // The last target becomes the next input. Each target contributes once, including a partial final window.
        Span<byte> size = stackalloc byte[4];
        for (int offset = 0; offset < ids.Length - 1; offset += width)
        {
            var window = ids.AsSpan(offset, Math.Min(width + 1, ids.Length - offset));
            _count = checked(_count + 1);
            _positions += window.Length - 1L;
            if (Steps > _job.MaxTrainingSteps || _positions * _job.Epochs > int.MaxValue)
                throw new InvalidDataException("Dataset exceeds the assigned update limit.");
            if (_file == null) _windows.Add(window.ToArray());
            else
            {
                if (_file.Position + 4L * (window.Length + 1) > _job.Workload.LeaderScratchBytes)
                    throw new InvalidDataException("Encoded dataset exceeds the scratch reservation.");
                BinaryPrimitives.WriteInt32LittleEndian(size, window.Length);
                _file.Write(size);
                _file.Write(MemoryMarshal.AsBytes(window));
            }
        }
        ids.AsSpan().Clear();
    }

    internal IEnumerable<int[][]> Batches(CancellationToken ct)
    {
        for (int epoch = 0; epoch < _job.Epochs; epoch++)
        {
            if (_file != null) _file.Position = 0;
            for (int start = 0; start < _count; start += _job.SequencesPerStep)
            {
                ct.ThrowIfCancellationRequested();
                int n = Math.Min(_job.SequencesPerStep, _count - start);
                var batch = new int[n][];
                for (int i = 0; i < n; i++)
                    batch[i] = _file == null ? _windows[start + i] : Next(_file);
                yield return batch;
            }
        }
    }

    private int[] Next(FileStream file)
    {
        Span<byte> size = stackalloc byte[4];
        file.ReadExactly(size);
        var length = BinaryPrimitives.ReadInt32LittleEndian(size);
        if (length < 2 || length > _job.Workload.ChunkTokens + 1)
            throw new InvalidDataException("Invalid training window.");
        var sequence = GC.AllocateUninitializedArray<int>(length);
        file.ReadExactly(MemoryMarshal.AsBytes(sequence.AsSpan()));
        return sequence;
    }

    public void Dispose()
    {
        _file?.Dispose();
        foreach (var window in _windows) window.AsSpan().Clear();
        _windows.Clear();
    }
}
