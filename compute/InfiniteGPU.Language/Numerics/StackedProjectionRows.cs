using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>Borrow adjacent logical projections as a single linear operation. Each
/// underlying reader keeps its own weight scales and file offsets. Only one decoded
/// tile is needed, even for a tile that straddles the boundary between two readers.</summary>
internal sealed class StackedProjectionRows : IBFloat16Rows
{
    private readonly IBFloat16Rows[] _parts;
    public int Rows { get; }
    public int Columns => _parts[0].Columns;
    public bool SupportsBFloat16 => _parts[0].SupportsBFloat16;
    public float? ActivationScale => _parts[0].ActivationScale;
    public ActivationQuantization? Activation => _parts[0].Activation;
    internal int DirectRows { get; }
    internal long[] Sections { get; }

    private StackedProjectionRows(IBFloat16Rows[] parts)
    {
        _parts = parts;
        Sections = new long[parts.Length];
        for (int i = 0; i < parts.Length; ++i)
        {
            Sections[i] = parts[i].Rows;
            Rows = checked(Rows + parts[i].Rows);
            if (parts[i] is IMatrixVector vector) DirectRows = Math.Max(DirectRows, vector.MaxBatch);
        }
    }

    // A phase reader must retain its deterministic transfer order. Only independent
    // local files may cross a projection boundary within the same tile.
    internal static StackedProjectionRows? Local(IMatrixRows? first, IMatrixRows? second, IMatrixRows? third = null)
    {
        if (first is not (BlockMatrixReader or GgufMatrixRows) ||
            second is not (BlockMatrixReader or GgufMatrixRows) ||
            third is not (null or BlockMatrixReader or GgufMatrixRows)) return null;
        return (long)first.Rows + second.Rows + (third?.Rows ?? 0) <= int.MaxValue ? Create(first, second, third) : null;
    }

    internal bool Eligible(Tensor input)
    {
        if (input.dim() != 2 || input.size(0) <= DirectRows || !input.is_cpu() || input.dtype != ScalarType.Float32)
            return false;
        // For larger matrices the input gradient can still avoid separate reads
        // and additions. For inference keep the trial to a single conversion tile.
        return input.requires_grad && is_grad_enabled() ||
            (long)Rows * Columns <= PipelinePlanner.ConversionBufferBytes / sizeof(float);
    }

    internal static StackedProjectionRows? Create(IMatrixRows first, IMatrixRows second, IMatrixRows? third = null)
    {
        if (first is not IBFloat16Rows { Transposed: false } a ||
            second is not IBFloat16Rows b || !Matches(a, b)) return null;
        if (third == null) return new([a, b]);
        return third is IBFloat16Rows c && Matches(a, c) ? new([a, b, c]) : null;

        static bool Matches(IBFloat16Rows a, IBFloat16Rows b) =>
            !b.Transposed && a.Columns == b.Columns && a.SupportsBFloat16 == b.SupportsBFloat16 &&
            a.ActivationScale == b.ActivationScale && a.Activation == b.Activation;
    }

    public void ReadRows(int first, int count, Span<float> target, CancellationToken ct) =>
        Read(first, count, target, ct);

    public void ReadBFloat16Rows(int first, int count, Span<ushort> target, CancellationToken ct) =>
        Read(first, count, target, ct);

    private void Read<T>(int first, int count, Span<T> target, CancellationToken ct) where T : unmanaged
    {
        if (first < 0 || count < 0 || first > Rows - count || target.Length != (long)count * Columns)
            throw new ArgumentOutOfRangeException(nameof(count));
        foreach (var part in _parts)
        {
            if (count == 0) break;
            if (first >= part.Rows)
            {
                first -= part.Rows;
                continue;
            }

            int take = Math.Min(count, part.Rows - first);
            var view = target[..(take * Columns)];
            if (typeof(T) == typeof(float)) part.ReadRows(first, take, MemoryMarshal.Cast<T, float>(view), ct);
            else part.ReadBFloat16Rows(first, take, MemoryMarshal.Cast<T, ushort>(view), ct);
            target = target[view.Length..];
            first = 0;
            count -= take;
        }
    }

    public void Dispose() { } // StageWeights retains ownership of every reader.
}
