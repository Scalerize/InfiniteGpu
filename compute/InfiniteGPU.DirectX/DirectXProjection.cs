using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using ComputeSharp;
using InfiniteGPU.Language.Transformer;
using static TorchSharp.torch;

namespace InfiniteGPU.DirectX;

/// <summary>
/// A private cache of immutable projections belonging to one stage. No runtime HLSL, device
/// selection by DXGI LUID and no tensor reads from or writes to a network-selected pointer.
/// </summary>
public sealed class DirectXProjection : IFrozenLinearDevice, IDisposable
{
    private sealed record Band(int First, int Count, ReadOnlyBuffer<uint> Buffer);
    private sealed record Projection(Band[] Bands, int Rows, int Columns, int Packed);

    private readonly Dictionary<Tensor, Projection> _projections = new(ReferenceEqualityComparer.Instance);
    private readonly object _gate = new();
    private readonly GraphicsDevice _device;
    private readonly long _limit;
    private readonly int _bandLimit;
    private readonly int _minWeightElements;
    private ReadOnlyBuffer<float>? _input;
    private ReadWriteBuffer<float>? _output;
    private long _reserved;
    private bool _disposed;
    public string Name => _device.Name;
    public long Luid => Id(_device.Luid);
    public long ForwardCalls { get; private set; }
    public long BackwardCalls { get; private set; }
    public long MatrixBytes { get; private set; }
    public long ReservedBytes => _reserved;
    public int CachedMatrices => _projections.Count;
    public string? Failure { get; private set; }

    private static long Id(Luid value) => Unsafe.BitCast<Luid, long>(value);

    public static DirectXProjection Open(long? luid, long maxBytes, int minWeightElements = 128 * 1024,
        int maxBandBytes = 32 * 1024 * 1024)
    {
        if (maxBytes < 1024 * 1024 || minWeightElements < 1 || maxBandBytes is < 4096 or > 128 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maxBytes));
        var device = GraphicsDevice.QueryDevices(adapter =>
            adapter.IsHardwareAccelerated && (luid == null || Id(adapter.Luid) == luid)).FirstOrDefault();
        if (device == null) throw new NotSupportedException("No matching hardware DirectX adapter.");
        return new(device, maxBytes, minWeightElements, maxBandBytes);
    }

    private DirectXProjection(GraphicsDevice device, long maxBytes, int minWeightElements, int maxBandBytes)
    {
        _device = device;
        _limit = maxBytes;
        _minWeightElements = minWeightElements;
        _bandLimit = maxBandBytes;
    }

    public bool TryForward(Tensor input, Tensor weight, out Tensor output) => TryRun(input, weight, false, out output);
    public bool TryBackward(Tensor gradient, Tensor weight, out Tensor output) => TryRun(gradient, weight, true, out output);

    private bool TryRun(Tensor input, Tensor weight, bool backwards, out Tensor output)
    {
        output = null!;
        lock (_gate)
        {
            if (_disposed || Failure != null) return false;
            try
            {
                if (!weight.is_cpu() || weight.requires_grad || !input.is_cpu() || weight.dim() != 2 || input.dim() != 2 ||
                    weight.dtype is not (ScalarType.Float32 or ScalarType.BFloat16) || weight.dtype != input.dtype ||
                    weight.numel() < _minWeightElements || !weight.is_contiguous() || input.size(0) is < 1 or > 8192 ||
                    weight.size(0) is < 1 or > 2097152 || weight.size(1) is < 1 or > 1048576 ||
                    input.size(1) != weight.size(backwards ? 0 : 1)) return false;
                int tokens = checked((int)input.size(0));
                int inputs = checked((int)input.size(1));
                int outputs = checked((int)weight.size(backwards ? 1 : 0));
                if (!EnsureScratch(checked(inputs * tokens), checked(outputs * tokens))) return false;
                if (!_projections.TryGetValue(weight, out var matrix))
                {
                    if (Create(weight) is not { } entry) return false;
                    _projections.Add(weight, matrix = entry);
                }

                using var scope = NewDisposeScope();
                var source = input.to_type(ScalarType.Float32).contiguous();
                _input!.CopyFrom(MemoryMarshal.Cast<byte, float>(source.bytes));
                foreach (var band in matrix.Bands)
                {
                    if (!backwards && tokens <= 3)
                        _device.For(checked(band.Count * 64), tokens, new DecodeShader(band.Buffer, _input!, _output!,
                            inputs, outputs, band.First, matrix.Packed));
                    else
                    {
                        int columns = backwards ? outputs : band.Count;
                        _device.For(Round16(columns), Round16(tokens), new ProjectionShader(band.Buffer, _input!, _output!,
                            inputs, outputs, tokens, band.First, band.Count, backwards ? 1 : 0, matrix.Packed));
                    }
                }
                var result = empty(tokens, outputs, ScalarType.Float32, CPU);
                _output!.CopyTo(MemoryMarshal.Cast<byte, float>(result.bytes));
                output = (input.dtype == ScalarType.Float32 ? result : result.to_type(input.dtype)).MoveToOuterDisposeScope();
                if (backwards) BackwardCalls++;
                else ForwardCalls++;
                return true;
            }
            catch (Exception ex)
            {
                // A failed native callback must never escape TorchSharp's autograd boundary.
                // Discard the partial tensor. Future projections on this stage run entirely on CPU.
                Failure = ex.GetType().Name;
                output = null!;
                return false;
            }
        }
    }

    private static int Round16(int size) => (size + 15) & ~15;
    private static long Allocated(long bytes) => (bytes + 65535) & ~65535L;

    private bool EnsureScratch(int inputs, int outputs)
    {
        if (inputs > 16 * 1024 * 1024 || outputs > 16 * 1024 * 1024) return false;
        int previousIn = _input?.Length ?? 0;
        int previousOut = _output?.Length ?? 0;
        long extra = Allocated(4L * Math.Max(inputs, previousIn)) + Allocated(4L * Math.Max(outputs, previousOut))
            - Allocated(4L * previousIn) - Allocated(4L * previousOut);
        if (extra + _reserved > _limit) return false;
        if (inputs > previousIn)
        {
            _input?.Dispose();
            _input = _device.AllocateReadOnlyBuffer<float>(inputs);
        }
        if (outputs > previousOut)
        {
            _output?.Dispose();
            _output = _device.AllocateReadWriteBuffer<float>(outputs);
        }
        _reserved += extra;
        return true;
    }

    private Projection? Create(Tensor weight)
    {
        int rows = checked((int)weight.size(0));
        int columns = checked((int)weight.size(1));
        int packed = weight.dtype == ScalarType.BFloat16 ? 1 : 0;
        int rowBytes = checked(columns * (4 >> packed));
        if ((rowBytes & 3) != 0 || rowBytes > _bandLimit) return null;
        int perBand = Math.Min(65535, _bandLimit / rowBytes);
        // Keep a full band aligned with D3D12 dispatch limits, including a partial last band.
        long size = (rows / perBand) * Allocated((long)perBand * rowBytes) + Allocated((long)(rows % perBand) * rowBytes);
        if (size > _limit - _reserved) return null;
        var bands = new List<Band>((rows + perBand - 1) / perBand);
        try
        {
            for (int first = 0; first < rows; first += perBand)
            {
                int count = Math.Min(rows - first, perBand);
                using var slab = weight.narrow(0, first, count);
                var bits = MemoryMarshal.Cast<byte, uint>(slab.bytes);
                bands.Add(new(first, count, _device.AllocateReadOnlyBuffer<uint>(bits)));
            }
            _reserved += size;
            MatrixBytes += (long)rows * rowBytes;
            return new(bands.ToArray(), rows, columns, packed);
        }
        catch
        {
            foreach (var band in bands) band.Buffer.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var item in _projections.Values)
                foreach (var band in item.Bands) band.Buffer.Dispose();
            _projections.Clear();
            _input?.Dispose();
            _output?.Dispose();
            _reserved = 0;
        }
    }
}
