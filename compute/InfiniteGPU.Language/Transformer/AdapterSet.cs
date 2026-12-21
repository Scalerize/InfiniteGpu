using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

internal sealed record LowRankProjection(Tensor A, Tensor B)
{
    // alpha == rank. Keep adapters and gradient accumulation in FP32.
    public Tensor Forward(Tensor fp32Input, ScalarType outputType)
    {
        var result = F.linear(F.linear(fp32Input, A), B);
        return outputType == ScalarType.Float32 ? result : result.to_type(outputType);
    }
}

/// <summary>Train low-rank query/value projections. Frozen base tensors are never written to a checkpoint.</summary>
internal sealed class AdapterSet(int rank, Device device) : IDisposable
{
    private readonly SortedDictionary<string, Tensor> _parameters = new(StringComparer.Ordinal);
    private double _preparedNorm;
    private float _parameterBound = 1;

    public LowRankProjection? Create(string name, int seed, int width, int rows)
    {
        if (rank == 0) return null;
        using var scope = NewDisposeScope();
        var values = new float[checked(rank * width)];
        var random = new Random(2317 + seed);
        var bound = 1f / MathF.Sqrt(width);
        for (var i = 0; i < values.Length; i++) values[i] = (2 * random.NextSingle() - 1) * bound;
        var a = tensor(values, device: device).view(rank, width).requires_grad_(true);
        var b = zeros(rows, rank, ScalarType.Float32, device, requires_grad: true);
        _parameters.Add("base_model.model." + name + ".lora_A.weight", a.DetachFromDisposeScope());
        _parameters.Add("base_model.model." + name + ".lora_B.weight", b.DetachFromDisposeScope());
        return new LowRankProjection(a, b);
    }

    public double CheckGradients()
    {
        using var scope = NewDisposeScope();
        using var disabled = no_grad();
        // Squaring a finite FP32 gradient in its original dtype can overflow before clipping.
        // Widen first. The CPU path reads contiguous training buffers in place. On accelerators
        // accumulate on-device so preparation only synchronizes with the host once per stage.
        var accumulated = device.type == TorchSharp.DeviceType.CPU ? null : zeros(1, ScalarType.Float64, device);
        double result = 0;
        foreach (var parameter in _parameters.Values)
        {
            using var local = NewDisposeScope();
            using var gradient = parameter.grad ?? throw new InvalidOperationException("Missing gradient.");
            if (accumulated is not null)
                accumulated.add_(gradient.to_type(ScalarType.Float64).pow_(2).sum());
            else
            {
                var contiguous = gradient.is_contiguous() ? gradient : gradient.contiguous();
                result += SquaredNorm(MemoryMarshal.Cast<byte, float>(contiguous.bytes));
            }
        }
        if (accumulated is not null) result = accumulated.item<double>();
        if (!double.IsFinite(result)) throw new ArithmeticException("Training produced a non-finite gradient.");
        _preparedNorm = Math.Sqrt(result);
        return result;
    }

    private static double SquaredNorm(ReadOnlySpan<float> values)
    {
        var sums = Vector<double>.Zero;
        int i = 0;
        for (; i <= values.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            Vector.Widen(new Vector<float>(values[i..]), out var lower, out var upper);
            sums += lower * lower + upper * upper;
        }
        double result = Vector.Sum(sums);
        for (; i < values.Length; i++) result += (double)values[i] * values[i];
        return result;
    }

    public void Apply(double step)
    {
        if (!double.IsFinite(step) || step is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(step));
        // Bound every coordinate by the stage norm before mutating any of them.
        double bound = _parameterBound + _preparedNorm * Math.Max(step, (float)step);
        if (bound > float.MaxValue || (_preparedNorm > 0 && (float)step == 0))
            throw new ArithmeticException("Adapter update exceeds FP32 range.");
        using var scope = NewDisposeScope();
        using var disabled = no_grad();
        foreach (var parameter in _parameters.Values)
        {
            using var gradient = parameter.grad ?? throw new InvalidOperationException("Missing gradient.");
            parameter.add_(gradient, -step);
        }
        _parameterBound = Math.Min(float.MaxValue, MathF.BitIncrement((float)bound));
    }

    public void Clear()
    {
        foreach (var parameter in _parameters.Values) parameter.grad = null;
        _preparedNorm = 0;
    }

    public byte[] Snapshot()
    {
        using var disabled = no_grad();
        var header = new Dictionary<string, object>(StringComparer.Ordinal);
        int size = 0;
        foreach (var (key, tensorValue) in _parameters)
        {
            int end = checked(size + (int)tensorValue.numel() * sizeof(float));
            header.Add(key, new { dtype = "F32", shape = tensorValue.shape, data_offsets = new[] { size, end } });
            size = end;
        }
        var encoded = JsonSerializer.SerializeToUtf8Bytes(header);
        var headerLength = (encoded.Length + 7) & ~7;
        var result = GC.AllocateUninitializedArray<byte>(checked(8 + headerLength + size));
        BinaryPrimitives.WriteInt64LittleEndian(result, headerLength);
        result.AsSpan(8, headerLength).Fill(0x20);
        encoded.CopyTo(result, 8);
        var offset = 8 + headerLength;
        foreach (var parameter in _parameters.Values)
        {
            using var scope = NewDisposeScope();
            var data = parameter.is_cpu() && parameter.is_contiguous()
                ? parameter.bytes : parameter.detach().cpu().contiguous().bytes;
            data.CopyTo(result.AsSpan(offset));
            offset += data.Length;
        }
        return result;
    }

    public void Restore(byte[] bytes)
    {
        // Accept an exact, complete stage checkpoint, never a partial parameter update.
        if (bytes.Length < 10) throw new InvalidDataException("Missing adapter checkpoint.");
        var length = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        if (length is < 2 or > 16777216 || length > bytes.Length - 8)
            throw new InvalidDataException("Invalid checkpoint header.");
        using var metadata = JsonDocument.Parse(bytes.AsMemory(8, (int)length));
        var payload = bytes.AsSpan(8 + (int)length);
        int position = 0;
        if (metadata.RootElement.EnumerateObject().Count() != _parameters.Count)
            throw new InvalidDataException("Unexpected checkpoint parameter count.");
        foreach (var (key, value) in _parameters)
        {
            var item = metadata.RootElement.GetProperty(key);
            var offsets = item.GetProperty("data_offsets");
            int end = checked(position + (int)value.numel() * sizeof(float));
            if (item.GetProperty("dtype").GetString() != "F32" ||
                !item.GetProperty("shape").EnumerateArray().Select(d => d.GetInt64()).SequenceEqual(value.shape) ||
                offsets.GetArrayLength() != 2 || offsets[0].GetInt32() != position || offsets[1].GetInt32() != end)
                throw new InvalidDataException("Adapter shape or name mismatch.");
            position = end;
        }
        if (position != payload.Length) throw new InvalidDataException("Checkpoint length mismatch.");
        float bound = 0;
        foreach (var x in MemoryMarshal.Cast<byte, float>(payload))
        {
            if (!float.IsFinite(x)) throw new InvalidDataException("Non-finite adapter parameter.");
            bound = Math.Max(bound, Math.Abs(x));
        }
        using var disabled = no_grad();
        int at = 0;
        foreach (var parameter in _parameters.Values)
        {
            using var scope = NewDisposeScope();
            var native = empty(parameter.shape, ScalarType.Float32, CPU);
            var span = native.bytes;
            payload.Slice(at, span.Length).CopyTo(span);
            parameter.copy_(native);
            parameter.grad = null;
            at += span.Length;
        }
        _parameterBound = bound;
        _preparedNorm = 0;
    }

    public void Dispose()
    {
        foreach (var parameter in _parameters.Values) parameter.Dispose();
        _parameters.Clear();
    }
}
