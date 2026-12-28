using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using static InfiniteGPU.Mobile.Diagnostics.NeuralNetworks;

namespace InfiniteGPU.Mobile.Diagnostics;

/// <summary>A single-channel probe. With one channel NCHW and NHWC have identical storage.</summary>
internal static unsafe class NnapiConvolution
{
    internal sealed record Device(nint Handle, string Name, int Type, long FeatureLevel, string Version);

    internal static IReadOnlyList<Device> Discover()
    {
        Check(getDeviceCount(out uint count));
        if (count > 128) throw new InvalidDataException("Inventaire NNAPI invalide.");
        var result = new List<Device>();
        for (uint i = 0; i < count; i++)
        {
            if (getDevice(i, out var device) != 0 || device == 0 ||
                Device_getName(device, out var name) != 0 || Device_getType(device, out int type) != 0 ||
                Device_getFeatureLevel(device, out long level) != 0) continue;
            result.Add(new(device, DriverLabel(name), type, level, DriverVersion(device)));
        }
        return result;
    }

    private static string DriverLabel(nint text)
    {
        if (text == 0 || Marshal.PtrToStringUTF8(text) is not { } raw) return "inconnue";
        var value = new string(raw.Where(c => !char.IsControl(c)).Take(96).ToArray()).Trim();
        return value.Length > 0 ? value : "inconnue";
    }

    private static string DriverVersion(nint device)
    {
        // A missing vendor version must not prevent the convolution from running.
        try { return Device_getVersion(device, out var value) == 0 ? DriverLabel(value) : "indisponible"; }
        catch (EntryPointNotFoundException) { return "indisponible"; }
    }

    internal static float[] Execute(Device device, Convolution op, float[] input, float[] filter, bool quantized,
        Func<bool>? allowed = null)
    {
        if (op.Axes.Length != 2 || op.Groups != 1 || op.HasBias || op.Padding != PaddingMode.Explicit ||
            op.Axes.Any(axis => axis != new WindowAxis(1, 1, 0, 0)) || input.Length != 9 || filter.Length != 4)
            throw new NotSupportedException("Configuration non prise en charge par le diagnostic.");
        if (quantized && (!OperatingSystem.IsAndroidVersionAtLeast(30) || device.FeatureLevel < 30))
            throw new NotSupportedException("INT8 signé requiert NNAPI 1.3.");
        if (allowed?.Invoke() == false) throw new OperationCanceledException();

        byte[] source = Encode(input, quantized);
        byte[] weights = Encode(filter, quantized);
        byte[] output = new byte[quantized ? 4 : 16];
        Check(Model_create(out nint model));
        nint compilation = 0;
        nint execution = 0;
        try
        {
            // NDK operand codes INT32, TENSOR_FLOAT32, TENSOR_INT32, TENSOR_QUANT8_ASYMM_SIGNED.
            const int int32 = 1, tensorFloat = 3, tensorInt = 4, signed8 = 14;
            int tensor = quantized ? signed8 : tensorFloat;
            float scale = quantized ? 0.5f : 0;
            Add(model, tensor, [1, 3, 3, 1], scale);
            Add(model, tensor, [1, 2, 2, 1], scale);
            Add(model, quantized ? tensorInt : tensorFloat, [1], scale * scale);
            for (int i = 0; i < 4; i++) Add(model, int32, [], 0);
            Add(model, tensor, [1, 2, 2, 1], scale);
            fixed (byte* w = weights)
                Check(Model_setOperandValue(model, 1, w, (nuint)weights.Length));
            // Small constants are copied by NNAPI. Zero bias has the same bits for int32 and float.
            int* constants = stackalloc int[] { 0, 2, 1, 1, 0 }; // bias, VALID, width, height, no fused activation
            for (int i = 0; i < 5; i++)
                Check(Model_setOperandValue(model, i + 2, constants + i, sizeof(int)));
            uint* arguments = stackalloc uint[] { 0, 1, 2, 3, 4, 5, 6 };
            uint result = 7;
            const int conv2d = 3;
            Check(Model_addOperation(model, conv2d, 7, arguments, 1, &result));
            Check(Model_identifyInputsAndOutputs(model, 1, arguments, 1, &result));
            Check(Model_finish(model));
            nint selected = device.Handle;
            byte supported = 0;
            Check(Model_getSupportedOperationsForDevices(model, &selected, 1, &supported));
            if (supported == 0) throw new NotSupportedException("Convolution refusée par le pilote.");
            Check(Compilation_createForDevices(model, &selected, 1, out compilation));
            if (allowed?.Invoke() == false) throw new OperationCanceledException();
            if (allowed != null && OperatingSystem.IsAndroidVersionAtLeast(30) && device.FeatureLevel >= 30)
                Check(Compilation_setTimeout(compilation, 1_000_000_000));
            Check(Compilation_finish(compilation));
            if (allowed?.Invoke() == false) throw new OperationCanceledException();
            Check(Execution_create(compilation, out execution));
            if (allowed != null && OperatingSystem.IsAndroidVersionAtLeast(30) && device.FeatureLevel >= 30)
                Check(Execution_setTimeout(execution, 1_000_000_000));
            fixed (byte* x = source, y = output)
            {
                Check(Execution_setInput(execution, 0, null, x, (nuint)source.Length));
                Check(Execution_setOutput(execution, 0, null, y, (nuint)output.Length));
                Check(Execution_compute(execution));
            }
            return quantized
                ? output.Select(b => unchecked((sbyte)b) * scale).ToArray()
                : MemoryMarshal.Cast<byte, float>(output).ToArray();
        }
        finally
        {
            if (execution != 0) Execution_free(execution);
            if (compilation != 0) Compilation_free(compilation);
            Model_free(model);
        }
    }

    private static byte[] Encode(float[] values, bool quantized) => quantized
        ? values.Select(v => unchecked((byte)checked((sbyte)(v * 2)))).ToArray()
        : MemoryMarshal.AsBytes(values.AsSpan()).ToArray();

    private static void Add(nint model, int type, ReadOnlySpan<uint> dimensions, float scale)
    {
        fixed (uint* shape = dimensions)
        {
            var operand = new Operand { Type = type, Dimensions = shape, Rank = (uint)dimensions.Length, Scale = scale };
            Check(Model_addOperand(model, &operand));
        }
    }

    private static void Check(int status, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(status))] string? call = null)
    {
        if (status != 0) throw new InvalidOperationException($"NNAPI {call?.Split('(')[0]} ({status})");
    }
}
