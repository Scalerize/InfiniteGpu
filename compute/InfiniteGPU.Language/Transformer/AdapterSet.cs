using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using InfiniteGPU.Compute.Cluster;
using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

internal sealed record LowRankProjection(Tensor A, Tensor B, TensorTraining.Factor Input = default,
    TensorTraining.Factor Output = default)
{
    // alpha == rank. Keep adapters and gradient accumulation in FP32.
    public Tensor Forward(Tensor fp32Input, ScalarType outputType)
    {
        // The leader owns canonical factors. Build differentiable local views for each
        // graph, including after restore. A packed B never needs a dense temporary copy.
        var columns = Input.Width == 0 || Input.Width == A.size(1) ? A : A.narrow(1, Input.Offset, Input.Width);
        var hidden = F.linear(fp32Input, columns);
        Tensor result;
        if (Output.Width == 0 || Output.Width == B.size(0)) result = F.linear(hidden, B);
        else if (Output.Bands == 1) result = F.linear(hidden, B.narrow(0, Output.Offset, Output.Width));
        else
        {
            long stride = B.size(0) / Output.Bands;
            var parts = new Tensor[Output.Bands];
            for (int i = 0; i < parts.Length; ++i)
                parts[i] = F.linear(hidden, B.narrow(0, i * stride + Output.Offset, Output.Width / Output.Bands));
            result = cat(parts, -1);
        }
        return outputType == ScalarType.Float32 ? result : result.to_type(outputType);
    }
}

/// <summary>Train only the low-rank projections. Frozen base tensors are never written to a checkpoint.</summary>
internal sealed partial class AdapterSet(int rank, Device device, bool restoreOnly = false,
    StageDefinition? training = null) : IDisposable
{
    private readonly TransformerShape? _canonical = training?.Layers.Slice is { Index: 0 } ? training.Config.Shape : null;
    private readonly SortedDictionary<string, Tensor> _parameters = new(StringComparer.Ordinal);
    private double _preparedNorm;
    private float _parameterBound = 1;

    internal bool Enabled => rank != 0;

    internal (LowRankProjection?, LowRankProjection?) CreateLayer(TransformerShape shape, int layer)
    {
        if (!Enabled) return (null, null);
        var targets = AdapterLayout.Layer(_canonical ?? shape, layer);
        if (training == null)
            return (Create(targets.First, layer * 2), Create(targets.Second, layer * 2 + 1));
        var model = training.Config.Shape;
        var local = TensorTraining.Factors.For(model, layer, training.Layers.Slice);
        var full = TensorTraining.Factors.For(model, layer);
        return (Build(targets.First, layer * 2, local.FirstA, local.FirstB, full.FirstA.Width),
            Build(targets.Second, layer * 2 + 1, local.SecondA, local.SecondB, full.SecondA.Width));

        LowRankProjection Build(AdapterTarget target, int seed, TensorTraining.Factor a, TensorTraining.Factor b,
            int globalWidth) => _canonical == null
            ? Create(target, seed, globalWidth, a.Offset)
            : Create(target, seed) with { Input = a, Output = b };
    }

    internal LowRankProjection Create(AdapterTarget target, int seed, int globalWidth = 0, int offset = 0)
    {
        int width = target.Input, rows = target.Output;
        using var scope = NewDisposeScope();
        Tensor a, b;
        if (restoreOnly)
        {
            // A tensor rank cannot execute until its complete checkpoint has been validated.
            a = empty(rank, width, ScalarType.Float32, device);
            b = empty(rows, rank, ScalarType.Float32, device);
        }
        else
        {
            var values = new float[checked(rank * width)];
            var random = new Random(2317 + seed);
            if (globalWidth == 0) globalWidth = width;
            if (offset < 0 || offset > globalWidth - width)
                throw new InvalidDataException("Invalid adapter input interval.");
            var bound = 1f / MathF.Sqrt(globalWidth);
            // Advance the same row-major stream as the canonical initializer. A sharded
            // input retains only its columns and needs no copy of the complete factor.
            int cursor = 0;
            for (int row = 0; row < rank; ++row)
            {
                int skip = row == 0 ? offset : globalWidth - width;
                for (int i = 0; i < skip; ++i) random.NextSingle();
                for (int i = 0; i < width; ++i) values[cursor++] = (2 * random.NextSingle() - 1) * bound;
            }
            a = tensor(values, device: device).view(rank, width).requires_grad_(true);
            b = zeros(rows, rank, ScalarType.Float32, device, requires_grad: true);
        }
        _parameters.Add(target.CheckpointPrefix + "lora_A.weight", a.DetachFromDisposeScope());
        _parameters.Add(target.CheckpointPrefix + "lora_B.weight", b.DetachFromDisposeScope());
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

    public byte[] Snapshot(StageDefinition stage)
    {
        using var disabled = no_grad();
        var layout = new AdapterCheckpoint(stage);
        var result = layout.Allocate(out int offset);
        if (layout.Matrices.Length != _parameters.Count) throw new InvalidDataException("Unexpected adapter factors.");
        foreach (var matrix in layout.Matrices)
        {
            using var scope = NewDisposeScope();
            var parameter = _parameters[matrix.Name];
            if (parameter.size(0) != matrix.Rows || parameter.size(1) != matrix.Columns)
                throw new InvalidDataException("Unexpected adapter dimensions.");
            var data = parameter.is_cpu() && parameter.is_contiguous()
                ? parameter.bytes : parameter.detach().cpu().contiguous().bytes;
            data.CopyTo(result.AsSpan(offset));
            offset += data.Length;
        }
        if (offset != result.Length) throw new InvalidDataException("Inconsistent adapter layout.");
        return result;
    }

    public void Restore(byte[] bytes)
    {
        // Accept an exact, complete stage checkpoint, never a partial parameter update.
        if (bytes.Length < 10) throw new InvalidDataException("Missing adapter checkpoint.");
        var length = BinaryPrimitives.ReadInt64LittleEndian(bytes);
        if (length < 2 || length > bytes.Length - 8)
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
        float bound = Magnitude(payload);
        using var disabled = no_grad();
        int at = 0;
        foreach (var parameter in _parameters.Values)
        {
            using var scope = NewDisposeScope();
            var native = parameter.is_cpu() && parameter.is_contiguous() ? parameter :
                empty(parameter.shape, ScalarType.Float32, CPU);
            var span = native.bytes;
            payload.Slice(at, span.Length).CopyTo(span);
            if (!ReferenceEquals(native, parameter)) parameter.copy_(native);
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
