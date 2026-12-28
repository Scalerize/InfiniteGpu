using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>One projection with either a resident tensor or a bounded row reader.</summary>
internal readonly partial struct FrozenMatrix
{
    internal Tensor? Resident { get; }
    internal IMatrixRows? Rows { get; }
    private readonly ActivationQuantization? _activation;
    private readonly bool _transpose;
    private readonly GradientStep? _step;
    private readonly ExpertMatrixFile? _expert;
    private readonly int _expertIndex;
    internal bool Present => Resident is not null || Rows != null || _expert != null;

    internal Tensor ProjectFloat(Tensor input, CancellationToken ct, AdaptiveMatrix? optimizer, IFrozenLinearDevice? device)
    {
        using var scope = NewDisposeScope();
        var projection = Resident is not null && Resident.dtype != ScalarType.Float32
            ? new FrozenMatrix(Resident.to_type(ScalarType.Float32), _activation) : this;
        return projection.Project(input.to_type(ScalarType.Float32), null, ct, optimizer, device).MoveToOuterDisposeScope();
    }

    // The rank owns a potentially large BF16 matrix. Widen at most one tile of it
    // at a time and defer rounding the result until all ranks have been summed.
    internal Tensor PartialSum(Tensor input, Tensor? bias, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        Tensor output;
        if (Resident is { } weights)
        {
            long columns = weights.size(1), rows = weights.size(0);
            long tileRows = Math.Max(1L, PipelinePlanner.ConversionBufferBytes / sizeof(float) / columns);
            var features = (_activation is { } format ? ByteActivations.Apply(input, format) : input)
                .to_type(ScalarType.Float32);
            output = empty(features.size(0), rows, dtype: ScalarType.Float32, device: input.device);
            for (long first = 0; first < rows; first += tileRows)
            {
                ct.ThrowIfCancellationRequested();
                using var tile = NewDisposeScope();
                long take = Math.Min(tileRows, rows - first);
                var part = weights.narrow(0, first, take).to_type(ScalarType.Float32);
                output.narrow(1, first, take).addmm_(features, part.t(), beta: 0, alpha: 1);
            }
        }
        else
        {
            var source = Rows ?? throw new InvalidDataException("Missing attention projection.");
            output = _transpose ^ source.Transposed
                ? ProjectTransposed(source, input, null, ct, wide: true)
                : TiledLinear.Project(source, input, null, ct, 0, source.Rows, wide: true);
        }
        if (bias is not null) output.add_(bias);
        return output.MoveToOuterDisposeScope();
    }

    internal FrozenMatrix(Tensor? resident, ActivationQuantization? activation = null) =>
        (Resident, _activation) = (resident, activation);
    internal FrozenMatrix(ExpertMatrixFile expert, int index, GradientStep? step) =>
        (_expert, _expertIndex, _step) = (expert, index, step);
    internal FrozenMatrix(IMatrixRows rows, bool transpose, GradientStep? step = null) =>
        (Rows, _transpose, _step) = (rows, transpose, step);

    internal Tensor Project(Tensor input, Tensor? bias, CancellationToken ct, AdaptiveMatrix? optimizer,
        IFrozenLinearDevice? device, ProjectionTiming? timing = null)
    {
        if (Rows == null && _expert == null)
        {
            Tensor tensor = Resident ?? throw new InvalidDataException("Missing projection.");
            using var calibrated = _activation is { } format ? ByteActivations.Apply(input, format) : null;
            return FrozenLinear.Project(calibrated ?? input, tensor, bias, device, optimizer, timing);
        }
        if (input.requires_grad && is_grad_enabled())
        {
            if (_step == null || bias?.requires_grad == true)
                throw new InvalidOperationException("Streamed training requires immutable base projections.");
            ct.ThrowIfCancellationRequested();
            var token = _step.Cancellation;
            token.ThrowIfCancellationRequested();
            var result = InputDerivative.apply(input, new Projection(this, bias, _step, timing));
            if (!token.IsCancellationRequested && !_step.Failed) return result;
            result.Dispose();
            _step.Check();
            throw new OperationCanceledException(token);
        }
        return Read(input, bias, ct, false);
    }

    private Tensor Read(Tensor input, Tensor? bias, CancellationToken ct, bool derivative)
    {
        ct.ThrowIfCancellationRequested();
        using var active = _expert?.Open(_expertIndex);
        var source = active ?? Rows ?? throw new InvalidDataException("Missing streamed projection.");
        bool transposed = _transpose ^ source.Transposed ^ derivative;
        if (DenseVector.TryProject(source, input, bias, transposed, ct, out var output)) return output;
        return transposed ? ProjectTransposed(source, input, bias, ct) :
            TiledLinear.Project(source, input, bias, ct);
    }

    // Some checkpoints store [input, output] projections. Read contiguous rows, reduce in storage
    // order and apply bias once, avoiding a transposed copy and per-column file requests.
    internal static Tensor ProjectTransposed(IMatrixRows source, Tensor input, Tensor? bias, CancellationToken ct,
        bool wide = false)
    {
        if (input.size(-1) != source.Rows || bias is not null && bias.size(0) != source.Columns)
            throw new InvalidDataException("Incompatible transposed projection.");
        using var phase = PhasedWeights.Open(source, ct);
        source = phase.Rows;
        using var scope = NewDisposeScope();
        if (source.Transposed && source is IMatrixVector vector && input.numel() == source.Rows && input.is_cpu() &&
            input.dtype == ScalarType.Float32 && input.is_contiguous() && !is_grad_enabled())
        {
            var shape = input.shape;
            shape[^1] = source.Columns;
            var output = empty(shape, dtype: input.dtype, device: input.device);
            if (vector.TryMultiply(MemoryMarshal.Cast<byte, float>(input.bytes),
                MemoryMarshal.Cast<byte, float>(output.bytes), ct))
            {
                if (bias is not null) output.add_(bias);
                return output.MoveToOuterDisposeScope();
            }
        }
        int size = Math.Min(source.Rows, Math.Max(1, PipelinePlanner.ConversionBufferBytes / sizeof(float) / source.Columns));
        var reader = new MatrixTileReader(source, !wide && size == source.Rows ? input.dtype : ScalarType.Float32);
        var scratch = reader.Allocate(size);
        if (!wide && size == source.Rows)
        {
            reader.Read(0, size, scratch, ct);
            var weights = scratch.to(input.dtype, input.device);
            return nn.functional.linear(input, weights.t(), bias).MoveToOuterDisposeScope();
        }
        var dimensions = input.shape;
        dimensions[^1] = source.Columns;
        var result = zeros(dimensions, dtype: ScalarType.Float32, device: input.device);
        for (int i = 0; i < source.Rows; i += size)
        {
            ct.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int take = Math.Min(size, source.Rows - i);
            var view = scratch.narrow(0, 0, take);
            reader.Read(i, take, view, ct);
            if (input.dtype == ScalarType.BFloat16 && source is not DenseMatrixRows { SupportsBFloat16: true })
                RoundBFloat16(view.bytes);
            var weights = view.to(input.device);
            var part = input.narrow(-1, i, take).to_type(ScalarType.Float32);
            if (part.ndim == 2) result.addmm_(part, weights);
            else result.add_(part.matmul(weights));
        }
        if (bias is not null) result.add_(bias);
        return (wide ? result : result.to_type(input.dtype)).MoveToOuterDisposeScope();
    }

    // Use the same BF16 coefficients as the forward projection, while accumulating partial
    // products in FP32. Round to nearest even in the existing tile without a second matrix.
    internal static void RoundBFloat16(Span<byte> tile)
    {
        var bits = MemoryMarshal.Cast<byte, uint>(tile);
        var vectors = MemoryMarshal.Cast<uint, Vector<uint>>(bits);
        foreach (ref var value in vectors)
        {
            var nan = Vector.GreaterThan(value & new Vector<uint>(0x7fffffffu), new Vector<uint>(0x7f800000u));
            var parity = (value >> 16) & Vector<uint>.One;
            var rounded = (value + new Vector<uint>(0x7fffu) + parity) & new Vector<uint>(0xffff0000u);
            value = Vector.ConditionalSelect(nan, new Vector<uint>(0x7fc00000u), rounded);
        }
        foreach (ref uint value in bits[(vectors.Length * Vector<uint>.Count)..])
            value = (value & 0x7fffffffu) > 0x7f800000u ? 0x7fc00000u :
                (value + 0x7fffu + ((value >> 16) & 1u)) & 0xffff0000u;
    }
}
