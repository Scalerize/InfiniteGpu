using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

/// <summary>Append-only frames of dense CPU tensors, one logical input window per frame.</summary>
internal sealed class ActivationStream : IDisposable
{
    private FileStream _stream;
    private readonly StageContext _context;
    private readonly int _parts;
    private int _index;
    private const int HeaderBytes = 9;
    private readonly long _limit;
    private static ReadOnlySpan<byte> Magic => "IGPA\x01"u8;

    public ActivationStream(StageContext context, bool writing)
    {
        _limit = (long)context.Limits.MaxActivationMiB << 20;
        _context = context;
        _parts = writing ? 1 : context.Parameters.Partition?.Join?.Length ?? 1;
        if (_parts < 1 || _parts > context.Limits.MaxParallelWindows)
            throw new InvalidDataException("Invalid number of activation streams.");
        _stream = new FileStream(writing ? context.OutputPath : InputFile(),
            writing ? FileMode.CreateNew : FileMode.Open, writing ? FileAccess.Write : FileAccess.Read,
            FileShare.Read, 65536, FileOptions.SequentialScan);
        try
        {
            if (writing)
            {
                _stream.Write(Magic);
                WriteInteger(context.OutputBoundary);
            }
            else ValidateInput();
        }
        catch
        {
            _stream.Dispose();
            throw;
        }
    }

    private string InputFile() => _parts == 1 ? _context.InputPath :
        Path.Combine(_context.Directory, $"input.{_index}.activation");

    public bool End
    {
        get
        {
            if (_stream.Position != _stream.Length) return false;
            if (_index + 1 == _parts) return true;
            _stream.Dispose();
            _index++;
            _stream = new FileStream(InputFile(), FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            ValidateInput();
            return false;
        }
    }

    private long _total;
    private void ValidateInput()
    {
        ValidateHeader(_stream, _context.InputBoundary, _limit - _total);
        _total += _stream.Length;
    }

    internal static void ValidateHeader(Stream stream, int expected, long maximum)
    {
        Span<byte> header = stackalloc byte[Magic.Length];
        stream.ReadExactly(header);
        if (stream.Length <= HeaderBytes || stream.Length > maximum ||
            !header.SequenceEqual(Magic) || ReadInteger(stream) != expected)
            throw new InvalidDataException("Mismatched activation stage or file size.");
    }
    public void ExpectEnd()
    {
        if (!End) throw new InvalidDataException("Unexpected trailing activations.");
    }

    // Codebooks are already in row-major order. Avoid a second full matrix and a native allocation.
    internal static void WriteCodes(string path, IReadOnlyList<int[]> frames, int books)
    {
        long length = CodebookReceipt.Size(frames.Count, books);
        using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        target.Write(Magic);
        WriteInteger(target, 1); // The next pipeline stage starts at the codec.
        WriteInteger(target, 1);
        WriteInteger(target, 3); // Int32
        WriteInteger(target, 2);
        WriteInteger(target, frames.Count);
        WriteInteger(target, books);
        foreach (var frame in frames)
        {
            if (frame.Length != books) throw new InvalidDataException("Mismatched codebook row.");
            target.Write(MemoryMarshal.AsBytes(frame.AsSpan()));
        }
        if (target.Position != length) throw new InvalidDataException("Unexpected codebook activation length.");
    }

    public void Write(params ReadOnlySpan<Tensor> tensors)
    {
        WriteInteger(tensors.Length);
        foreach (var t in tensors)
        {
            using var scope = NewDisposeScope();
            var value = t.contiguous();
            var code = value.dtype switch
            {
                ScalarType.Float32 => 1,
                ScalarType.Int64 => 2,
                ScalarType.Int32 => 3,
                _ => throw new InvalidDataException("Unsupported activation type.")
            };
            WriteInteger(code);
            WriteInteger(value.shape.Length);
            foreach (long d in value.shape) WriteInteger(checked((int)d));
            if (value.bytes.Length > _limit - _stream.Position)
                throw new InvalidDataException("Activation exceeds TaskLimits:Pipelines:MaxActivationMiB.");
            _stream.Write(value.bytes);
        }
        _context.FrameEnds?.Add(_stream.Position - HeaderBytes);
    }

    // Only the isolated worker interprets frame boundaries. The host transfers opaque, named artifacts.
    internal static int Split(StageContext context)
    {
        var ends = context.FrameEnds!;
        int requested = context.Parameters.Partition!.MaxWindows;
        if (requested > context.Limits.MaxParallelWindows || ends.Count == 0)
            throw new InvalidDataException("Invalid window count.");
        long limit = (long)context.Limits.MaxActivationMiB << 20;
        int maximum = (int)Math.Min(requested, (limit - ends[^1]) / HeaderBytes);
        var parts = WindowPlanner.Split(ends, maximum);
        if (parts.Length == 1) return 1;
        using var source = File.OpenRead(context.OutputPath);
        var header = new byte[HeaderBytes];
        source.ReadExactly(header);
        if (source.Length != checked(HeaderBytes + ends[^1])) throw new InvalidDataException("Trailing activation bytes.");
        var buffer = new byte[131072];
        for (int i = 0; i < parts.Length; i++)
        {
            using var target = new FileStream(Path.Combine(context.Directory, $"result.{i}.bin"), FileMode.CreateNew,
                FileAccess.Write, FileShare.None);
            target.Write(header);
            long end = ends[parts[i].End - 1] + HeaderBytes;
            while (source.Position < end)
            {
                context.Cancellation.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, end - source.Position);
                source.ReadExactly(buffer.AsSpan(0, count));
                target.Write(buffer, 0, count);
            }
        }
        return parts.Length;
    }

    /// <summary>Middle layers need only their assigned activations. Tokenization and output reduction stay at the edges.</summary>
    internal static PipelineReply TransformRows(StageContext context, int width, int positions, Func<Tensor, Tensor> transform)
    {
        using var input = new ActivationStream(context, false);
        using var output = new ActivationStream(context, true);
        while (!input.End)
        {
            context.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            var source = input.ReadBounded(ActivationLimit.Floats(3, positions, width))[0];
            if (source.dtype != ScalarType.Float32 || source.shape is not [1, var length, var hidden] ||
                length > positions || hidden != width)
                throw new InvalidDataException("Invalid intermediate sequence.");
            output.Write(transform(source));
        }
        return new(Format: "igpa");
    }

    public Tensor[] Read(int count) => Read(count, []);

    internal Tensor[] ReadBounded(params ReadOnlySpan<ActivationLimit> limits) => Read(limits.Length, limits);

    private Tensor[] Read(int count, ReadOnlySpan<ActivationLimit> limits)
    {
        if (End || ReadInteger() != count) throw new InvalidDataException("Invalid activation count.");
        var tensors = new Tensor[count];
        for (int i = 0; i < count; i++)
        {
            var (type, size) = ReadInteger() switch
            {
                1 => (ScalarType.Float32, 4),
                2 => (ScalarType.Int64, 8),
                3 => (ScalarType.Int32, 4),
                _ => throw new InvalidDataException("Invalid activation type.")
            };
            int rank = ReadInteger();
            if (rank is < 0 or > 16) throw new InvalidDataException("Invalid activation rank.");
            if (!limits.IsEmpty && (limits[i].Type != type || limits[i].Rank != rank))
                throw new InvalidDataException("Unexpected activation type or rank.");
            var shape = new long[rank];
            long bytes = size;
            for (int n = 0; n < rank; n++)
            {
                shape[n] = ReadInteger();
                if (shape[n] <= 0) throw new InvalidDataException("Invalid activation shape.");
                bytes = checked(bytes * shape[n]);
            }
            if (bytes > _stream.Length - _stream.Position) throw new InvalidDataException("Truncated activation tensor.");
            if (!limits.IsEmpty && bytes / size > limits[i].Elements)
                throw new InvalidDataException("Activation exceeds the model's tensor dimensions.");
            var value = type == ScalarType.Float32 ? CpuStorage.Parameter(shape, type, CPU) : empty(shape, type, device: CPU);
            var data = value.bytes;
            _stream.ReadExactly(data);
            if (type == ScalarType.Float32 && !Finite(MemoryMarshal.Cast<byte, float>(data)))
                throw new InvalidDataException("Non-finite activation value.");
            tensors[i] = value;
        }
        return tensors;
    }

    // The destination is contiguous CPU storage. Check it directly so that validation never
    // allocates another full-size tensor or keeps a mask alive for the lifetime of the frame.
    internal static bool Finite(ReadOnlySpan<float> values)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            foreach (var group in MemoryMarshal.Cast<float, Vector<float>>(values))
            {
                if (!Vector.AllWhereAllBitsSet(Vector.IsFinite(group))) return false;
                i += Vector<float>.Count;
            }
        }
        for (; i < values.Length; ++i)
            if (!float.IsFinite(values[i])) return false;
        return true;
    }

    private int ReadInteger() => ReadInteger(_stream);

    internal static int ReadInteger(Stream input)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        input.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt32LittleEndian(bytes);
    }

    private void WriteInteger(int value) => WriteInteger(_stream, value);

    private static void WriteInteger(Stream target, int value)
    {
        Span<byte> bytes = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        target.Write(bytes);
    }

    public void Dispose() => _stream.Dispose();
}
