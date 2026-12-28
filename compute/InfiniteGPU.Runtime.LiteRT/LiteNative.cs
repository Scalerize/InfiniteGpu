using System.Runtime.InteropServices;

namespace InfiniteGPU.Runtime.LiteRT;

// LiteRT 2.5 stable C ABI. The model and device libraries ship with the application.
internal static unsafe partial class LiteNative
{
    // LiteRtEnvOption contains a 16-byte LiteRtAny discriminated union on 64-bit ABIs.
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    internal struct EnvironmentOption
    {
        [FieldOffset(0)] internal int Tag;
        [FieldOffset(8)] internal int Kind;
        [FieldOffset(16)] internal long Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RankedType
    {
        internal int Element;
        internal uint RankAndFlags;
        internal fixed int Dimensions[8];
        internal fixed uint Strides[8];
    }

    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtCreateEnvironment(int count, EnvironmentOption* options, out nint environment);
    [LibraryImport("libLiteRt")]
    internal static partial void LiteRtDestroyEnvironment(nint environment);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtCreateModelFromBuffer(nint environment, byte* address, nuint bytes, out nint model);
    [LibraryImport("libLiteRt")]
    internal static partial void LiteRtDestroyModel(nint model);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtCreateOptions(out nint options);
    [LibraryImport("libLiteRt")]
    internal static partial void LiteRtDestroyOptions(nint options);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtSetOptionsHardwareAccelerators(nint options, int accelerators);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtCreateCompiledModel(nint environment, nint model, nint options, out nint compiled);
    [LibraryImport("libLiteRt")]
    internal static partial void LiteRtDestroyCompiledModel(nint compiled);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtCompiledModelIsNonCpuFullyAccelerated(nint compiled, out byte fully);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtCompiledModelGetDelegationMetrics(nint compiled, out nint metrics);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtGetDelegationMetricsTotalNodeCount(nint metrics, out int nodes);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtGetNumDelegationMetricsAccelerators(nint metrics, out nuint count);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtGetDelegationMetricsAccelerator(nint metrics, nuint index, out nint accelerator);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtGetAcceleratorDelegationMetricsHardwareType(nint accelerator, out int hardware);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtGetAcceleratorDelegationMetricsDelegatedNodeCount(nint accelerator, out int nodes);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtGetCompiledModelInputBufferRequirements(nint compiled, nuint signature, nuint index, out nint requirements);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtGetCompiledModelOutputBufferRequirements(nint compiled, nuint signature, nuint index, out nint requirements);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtCreateManagedTensorBufferFromRequirements(nint environment, RankedType* tensor, nint requirements, out nint buffer);
    [LibraryImport("libLiteRt")]
    internal static partial void LiteRtDestroyTensorBuffer(nint buffer);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtGetTensorBufferPackedSize(nint buffer, out nuint bytes);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtGetTensorBufferTensorType(nint buffer, RankedType* tensor);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtLockTensorBuffer(nint buffer, out nint address, int mode);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtUnlockTensorBuffer(nint buffer);
    [LibraryImport("libLiteRt")]
    internal static partial int LiteRtRunCompiledModel(nint compiled, nuint signature, nuint inputCount, nint* inputs, nuint outputCount, nint* outputs);
}
