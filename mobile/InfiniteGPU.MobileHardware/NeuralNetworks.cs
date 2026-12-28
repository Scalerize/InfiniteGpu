using System.Runtime.InteropServices;

namespace InfiniteGPU.Mobile.Diagnostics;

// NDK NeuralNetworks.h, Android 10+. Use one explicit device per compilation.
internal static unsafe partial class NeuralNetworks
{
    private const string Library = "libneuralnetworks.so";

    [StructLayout(LayoutKind.Sequential)]
    internal struct Operand
    {
        public int Type;
        public uint Rank;
        public uint* Dimensions;
        public float Scale;
        public int ZeroPoint;
    }

    [LibraryImport(Library, EntryPoint = "ANeuralNetworks_getDeviceCount")]
    internal static partial int getDeviceCount(out uint count);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworks_getDevice")]
    internal static partial int getDevice(uint index, out nint device);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksDevice_getName")]
    internal static partial int Device_getName(nint device, out nint name);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksDevice_getVersion")]
    internal static partial int Device_getVersion(nint device, out nint version);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksDevice_getType")]
    internal static partial int Device_getType(nint device, out int type);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksDevice_getFeatureLevel")]
    internal static partial int Device_getFeatureLevel(nint device, out long level);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksModel_create")]
    internal static partial int Model_create(out nint model);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksModel_addOperand")]
    internal static partial int Model_addOperand(nint model, Operand* operand);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksModel_setOperandValue")]
    internal static partial int Model_setOperandValue(nint model, int index, void* data, nuint length);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksModel_addOperation")]
    internal static partial int Model_addOperation(nint model, int operation, uint count, uint* inputs, uint outputCount, uint* outputs);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksModel_identifyInputsAndOutputs")]
    internal static partial int Model_identifyInputsAndOutputs(nint model, uint count, uint* inputs, uint outputCount, uint* outputs);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksModel_finish")]
    internal static partial int Model_finish(nint model);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksModel_getSupportedOperationsForDevices")]
    internal static partial int Model_getSupportedOperationsForDevices(nint model, nint* devices, uint count, byte* supported);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksCompilation_createForDevices")]
    internal static partial int Compilation_createForDevices(nint model, nint* devices, uint count, out nint compilation);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksCompilation_finish")]
    internal static partial int Compilation_finish(nint compilation);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksCompilation_setTimeout")]
    internal static partial int Compilation_setTimeout(nint compilation, ulong nanoseconds);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksExecution_create")]
    internal static partial int Execution_create(nint compilation, out nint execution);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksExecution_setInput")]
    internal static partial int Execution_setInput(nint execution, int index, Operand* type, void* buffer, nuint length);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksExecution_setOutput")]
    internal static partial int Execution_setOutput(nint execution, int index, Operand* type, void* buffer, nuint length);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksExecution_compute")]
    internal static partial int Execution_compute(nint execution);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksExecution_setTimeout")]
    internal static partial int Execution_setTimeout(nint execution, ulong nanoseconds);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksExecution_free")]
    internal static partial void Execution_free(nint execution);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksCompilation_free")]
    internal static partial void Compilation_free(nint compilation);

    [LibraryImport(Library, EntryPoint = "ANeuralNetworksModel_free")]
    internal static partial void Model_free(nint model);
}
