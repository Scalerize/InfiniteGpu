using System.Runtime.InteropServices;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>Exact-size backing for long-lived CPU tensors. A Torch storage, including every
/// narrow or transposed view, owns the unmanaged allocation until its last reference is gone.</summary>
internal static class CpuStorage
{
    private static long _live;
    internal static long LiveBytes => Interlocked.Read(ref _live);

    internal static Tensor Parameter(long[] shape, ScalarType dtype, Device device)
    {
        // On Windows a series of resident 2 MiB matrices can commit 25% extra, and
        // individual 16 or 32 MiB matrices up to twice their logical size. Small weights
        // are better served by the native pool than by a separate allocation per vector.
        if (OperatingSystem.IsWindows() && device.type == TorchSharp.DeviceType.CPU)
        {
            long bytes = Bytes(shape, dtype);
            if (bytes >= 2L << 20) return Allocate(shape, dtype, bytes);
        }
        return empty(shape, dtype: dtype, device: device);
    }

    internal static Tensor Empty(long[] shape, ScalarType dtype) => Allocate(shape, dtype, Bytes(shape, dtype));

    private static long Bytes(long[] shape, ScalarType dtype)
    {
        long bytes = dtype switch
        {
            ScalarType.Float32 => sizeof(float),
            ScalarType.BFloat16 or ScalarType.Float16 => sizeof(ushort),
            _ => throw new ArgumentOutOfRangeException(nameof(dtype))
        };
        foreach (long dimension in shape)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(dimension);
            bytes = checked(bytes * dimension);
        }
        return bytes;
    }

    private static Tensor Allocate(long[] shape, ScalarType dtype, long bytes)
    {
        if (bytes == 0) return empty(shape, dtype: dtype, device: CPU);
        var allocation = new Allocation(bytes);
        nint tensor;
        try
        {
            // The LibTorchSharp factory used by torch.tensor uses an external buffer when
            // both types and devices agree. Passing the same dtype avoids any conversion.
            tensor = New(allocation.Data, allocation.OnRelease, shape, shape.Length, (sbyte)dtype,
                (sbyte)dtype, (int)CPU.type, CPU.index, false);
            if (tensor == 0)
            {
                CheckForErrors();
                throw new InvalidOperationException("Failed to create a CPU tensor.");
            }
        }
        catch
        {
            allocation.Release();
            throw;
        }
        return Tensor.UnsafeCreateTensor(tensor);
    }

    private sealed class Allocation
    {
        private nint _original;
        private GCHandle _lifetime;
        private readonly long _bytes;
        internal nint Data { get; }
        internal Deleter OnRelease { get; }

        internal Allocation(long bytes)
        {
            _bytes = bytes;
            OnRelease = _ => Release();
            _original = Marshal.AllocHGlobal(checked((nint)(bytes + 63)));
            Data = (_original + 63) & ~(nint)63;
            try
            {
                _lifetime = GCHandle.Alloc(this);
                Interlocked.Add(ref _live, bytes);
            }
            catch
            {
                Marshal.FreeHGlobal(_original);
                throw;
            }
        }

        // A failed native constructor can itself free the storage. The catch above can
        // safely make a second attempt, without freeing a newer allocation at that address.
        internal void Release()
        {
            nint memory = Interlocked.Exchange(ref _original, 0);
            if (memory == 0) return;
            Marshal.FreeHGlobal(memory);
            Interlocked.Add(ref _live, -_bytes);
            _lifetime.Free();
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void Deleter(nint data);

    [DllImport("LibTorchSharp", EntryPoint = "THSTensor_new")]
    private static extern nint New(nint data, Deleter release, [In] long[] dimensions, int rank, sbyte source,
        sbyte target, int deviceType, int deviceIndex, [MarshalAs(UnmanagedType.U1)] bool gradients);
}
