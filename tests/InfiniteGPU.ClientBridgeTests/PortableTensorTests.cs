using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Compute.Storage;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;
using Region = InfiniteGPU.Runtime.TensorRegion;

internal sealed partial class PortableTensorTests(IKernelChannel channel, CancellationToken ct,
    Action<KernelCall, RegionResult>? inspect = null)
{
    private static readonly KernelLimits Cpu = new(1, false, false);

    private void Report(string message)
    {
        if (inspect == null) Console.WriteLine(message);
    }

    internal async Task RunAsync()
    {
        await CheckWidthsAsync();
        await CheckUnsignedAsync();
        await CheckScaledAsync(false);
        await CheckScaledAsync(true);
        Report("PASS FP8 E4M3FN managed products over the phone channel, FP32 intermediate, " +
            "grouped BF16, non-finite, phase and port checks.");
        await CheckTilesAsync();
        await CheckPackedProductsAsync();
        await CheckOverflowAsync();
        await CheckAlignmentAsync();
        await CheckChannelsAsync(false);
        await CheckChannelsAsync(true);
        await CheckCoordinatesAsync();
        await CheckSelectionsAsync();
        CheckInvalidBuffers();
        CheckBoundReference();
        Report("PASS typed portable IPC, all scalar widths, signed/unsigned affine channels, " +
            "finite and index checks, bound CPU reference and strict output shapes.");
    }

    private async Task CheckWidthsAsync()
    {
        foreach (var (type, buffer) in new (ScalarType, byte[])[]
        {
            (ScalarType.Bool, [1, 0, 0, 1]),
            (ScalarType.UInt8, [0, 127, 128, 255]),
            (ScalarType.Int8, [128, 255, 0, 127]),
            (ScalarType.Int32, Raw<int>([int.MinValue, 0, 1, int.MaxValue])),
            (ScalarType.Int64, Raw<long>([long.MinValue, 0, (1L << 54) + 1, long.MaxValue])),
            (ScalarType.Float32, Raw<float>([-0f, 0f, float.Epsilon, -5.5f])),
            (ScalarType.Float64, Raw<double>([-0d, Math.PI, double.Epsilon, double.MaxValue])),
            (ScalarType.Complex64, Raw<float>([1f, 2f, -3f, 4f, 5f, -6f, -7f, -8f]))
        })
        {
            var graph = new Region([new(type, [4])], [new(new TensorBitCast(type), [0])], [1], 4096);
            var result = await RoundTripAsync(graph, [buffer]);
            Check(result.Target.Provider == "ManagedCpu" && result.Tensors[0].AsSpan().SequenceEqual(buffer));
            for (int pass = 0; pass < 3; pass++)
            {
                var sample = PhoneProbeInputs.Create(graph, pass, true, default);
                PhoneKernel.ValidateInputs(graph, sample, default);
                Check(!sample[0].AsSpan().SequenceEqual(buffer) &&
                    PhoneProbeInputs.Create(graph, pass, true, default)[0].SequenceEqual(sample[0]));
            }
        }
    }

    private async Task CheckUnsignedAsync()
    {
        var copy = new Region([new(ScalarType.UInt64, [3])],
            [new(new TensorOperation(OperationKind.Identity), [0])], [1], 4096);
        var original = Raw<ulong>([0, 1UL << 63, ulong.MaxValue]);
        var result = await RoundTripAsync(copy, [original]);
        Check(result.Tensors[0].SequenceEqual(original));
        Check(PortableRegionGraph.Header(copy.Values[0]).AsSpan().IndexOf("<u8"u8) >= 0);
        var sample = PhoneProbeInputs.Create(copy, 1, true, default);
        Check(PhoneKernel.ValidateInputs(copy, sample, default) && BitConverter.ToUInt64(sample[0]) >= 1UL << 63);
        Reject(() => PhoneKernel.ValidateInputs(copy, [original[..^1]], default));
        var xor = new Region([new(ScalarType.Int64, [2])],
            [new(new TensorSeries(OperationKind.ReduceXor), [0])], [1], 4096);
        var bits = await RoundTripAsync(xor, [Raw<long>([long.MinValue, long.MaxValue])]);
        Check(xor.Values[1].Type == ScalarType.UInt64 && bits.Tensors[0].SequenceEqual(Raw<ulong>([ulong.MaxValue])));
    }

    private async Task CheckScaledAsync(bool grouped)
    {
        long[] shape = grouped ? [2, 16, 16] : [16, 16];
        var matrix = new TensorSpec(ScalarType.Float8E4M3FN, shape);
        var scales = new TensorSpec(ScalarType.Float32, grouped ? [2, 16] : []);
        var operation = new MatrixRoutine(grouped ? MatrixFunction.GroupedFloat8 : MatrixFunction.ScaledFloat8);
        TensorSpec[] inputs = [matrix, matrix, scales, scales];
        RegionStep product = new(operation, [0, 1, 2, 3]);
        var graph = new Region(inputs, [product], [4], 1 << 20);
        Check(!PhoneAcceleration.CanAccelerate(graph));
        foreach (var phase in new[] { RegionPhase.Forward, RegionPhase.Backward })
        {
            try { _ = new Region(inputs, [product], [4], 1 << 20) { Phase = phase }; }
            catch (NotSupportedException) { continue; }
            throw new Exception("A reduced precision training phase was admitted.");
        }
        Check(PortableRegionGraph.Header(matrix).AsSpan().IndexOf("|u1"u8) >= 0);
        Check(PhoneKernel.ValidateInputs(graph, PhoneProbeInputs.Create(graph, 1, true, default), default));

        // A signed and subnormal diagonal times an identity has an exact FP32 / BF16 oracle.
        byte[] left = new byte[matrix.Bytes], right = new byte[matrix.Bytes];
        var expected = new float[left.Length];
        byte[] codes = [0x7e, 0xfe, 0x01, 0x81, 0x38, 0xb8, 0x00, 0x80];
        float[] values = [448, -448, 1f / 512, -1f / 512, 1, -1, 0, 0];
        for (int i = 0; i < left.Length; i += 256)
            for (int j = 0; j < 16; j++)
            {
                int cell = i + 17 * j;
                left[cell] = codes[j % 8];
                right[cell] = 0x38;
                expected[cell] = values[j % 8] * (i == 0 ? 1 : 2);
            }
        float[] row = grouped ? [.. Enumerable.Repeat(2f, 16), .. Enumerable.Repeat(4f, 16)] : [2f];
        byte[][] data = [left, right, Raw<float>(row), Raw<float>(Enumerable.Repeat(.5f, row.Length).ToArray())];
        var result = await RoundTripAsync(graph, data);
        Check(result.ObservedTarget.Provider == "ManagedCpu");
        if (grouped)
        {
            var output = graph.Values[4];
            Check(output.Type == ScalarType.BFloat16 && output.PhysicalPort().Dimensions.AsSpan().SequenceEqual([2L, 16, 16, 2]));
            Check(result.Tensors[0].SequenceEqual(Raw<ushort>(expected.Select(v =>
                (ushort)(BitConverter.SingleToUInt32Bits(v) >> 16)).ToArray())));
            foreach (ushort invalid in new ushort[] { 0x7f80, 0xff80, 0x7fc0, 0xffff })
            {
                byte[] forged = result.Tensors[0].ToArray();
                BitConverter.TryWriteBytes(forged.AsSpan(^2), invalid);
                Reject(() => PhoneKernel.ValidateOutputs(graph, data, result with { Tensors = [forged] }, default));
            }
            // BF16 is terminal. A hidden BF16 edge cannot be passed to another operation.
            Reject(() => PortableRegionGraph.Compile(new Region(inputs,
                [product, new(new TensorOperation(OperationKind.Identity), [4])], [5], 1 << 20)));
        }
        else
        {
            Check(result.Tensors[0].SequenceEqual(Raw<float>(expected)));
            // A checked FP32 intermediate remains eligible when only its integer view is returned.
            var chained = new Region(inputs, [product, new(new TensorBitCast(ScalarType.Int32), [4])], [5], 1 << 20);
            Check((await RoundTripAsync(chained, data)).Tensors[0].SequenceEqual(Raw<float>(expected)));
        }

        foreach (byte invalid in new byte[] { 0x7f, 0xff })
        {
            var forged = left.ToArray();
            forged[^1] = invalid;
            Reject(() => PhoneKernel.ValidateInputs(graph, [forged, right, data[2], data[3]], default));
        }
        var badScale = data[3].ToArray();
        BitConverter.TryWriteBytes(badScale, float.PositiveInfinity);
        Reject(() => PhoneKernel.ValidateInputs(graph, [left, right, data[2], badScale], default));
        Reject(() => PortableRegionGraph.Compile(new Region(inputs, [product], [0, 4], 1 << 20)));
        // Keep the physical byte shape intact but corrupt the logical type tag.
        var wire = PortableRegionGraph.Compile(graph);
        int label = wire.AsSpan().IndexOf("E4M3FN"u8);
        Check(label >= 0);
        wire[label + 5] = (byte)'X';
        Check(PortableRegionGraph.Describe(graph, wire).PortableProfile == null);
        Reject(() => PortableRegionGraph.Read(wire));
    }

    private async Task CheckOverflowAsync()
    {
        var op = new GradientScale(GradientScaleStage.Overflow);
        var check = new Region([new(ScalarType.Float32, [2]), new(ScalarType.Float32, [])],
            [new(op, [0, 1])], [2], 4096);
        var ordinary = new Region([check.Values[0], check.Values[1]],
            [new(op, [0, 1]), new(new TensorOperation(OperationKind.Identity), [0])], [2, 3], 4096);
        var unscale = new Region([check.Values[0], check.Values[1]],
            [new(new GradientScale(GradientScaleStage.Unscale), [0, 1])], [2], 4096);
        foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
        {
            byte[][] inputs = [Raw<float>([1, invalid]), Raw<float>([0])];
            Check(!PhoneKernel.ValidateInputs(check, inputs, default));
            Check((await RoundTripAsync(check, inputs)).Tensors.Single().SequenceEqual(Raw<float>([1])));
            Reject(() => PhoneKernel.ValidateInputs(ordinary, inputs, default));
            Reject(() => PhoneKernel.ValidateInputs(check, [inputs[0], Raw<float>([invalid])], default));
            inputs[1] = Raw<float>([0.5f]);
            var result = await RoundTripAsync(unscale, inputs);
            Check(BitConverter.ToSingle(result.Tensors[0]) == .5f &&
                BitConverter.ToSingle(result.Tensors[0], 4).Equals(invalid));
            Reject(() => PhoneKernel.ValidateOutputs(unscale, inputs, result with
                { Tensors = [Raw<float>([invalid, .5f])] }, default));
            Reject(() => PhoneKernel.ValidateOutputs(unscale, inputs, result with
                { Tensors = [Raw<float>([.5f, 0])] }, default));
            Reject(() => PhoneKernel.ValidateInputs(unscale, [inputs[0], Raw<float>([invalid])], default));
        }
    }

    private async Task CheckAlignmentAsync()
    {
        var scores = new TensorSpec(ScalarType.Float32, [3, 2, 3]);
        var labels = new TensorSpec(ScalarType.Int64, [2, 2]);
        var vector = new TensorSpec(ScalarType.Float32, [2]);
        var forward = new Region([scores, labels],
            [new(Alignment(CtcPort.LogAlpha), [0, 1])], [2], 4096) { Phase = RegionPhase.Forward };
        byte[][] data = [new byte[scores.Bytes], Raw<long>([1, 2, 1, 1])];
        var states = await RoundTripAsync(forward, data);
        var alpha = states.Tensors.Single();
        // After the second time step only distinct labels have reached state three.
        Check(float.IsFinite(BitConverter.ToSingle(alpha, 8 * sizeof(float))));
        Check(float.IsNegativeInfinity(BitConverter.ToSingle(alpha, 23 * sizeof(float))));
        var reverse = new Region([vector, scores, labels, vector, forward.Values[2]],
            [new(Alignment(CtcPort.Gradient), [0, 1, 2, 3, 4])], [5], 4096) { Phase = RegionPhase.Backward };
        byte[][] input = [Raw<float>([1, 1]), data[0], data[1], Raw<float>([0, 0]), alpha];
        Check(!PhoneKernel.ValidateInputs(reverse, input, default));
        Check((await RoundTripAsync(reverse, input)).Tensors.Single().Length == scores.Bytes);
        foreach (var (position, value) in new[] { (0, float.NegativeInfinity), (8, float.NegativeInfinity),
            (2, float.PositiveInfinity), (23, 0f), (23, float.NaN) })
        {
            var broken = alpha.ToArray();
            BitConverter.GetBytes(value).CopyTo(broken, position * sizeof(float));
            Reject(() => PhoneKernel.ValidateOutputs(forward, data, states with { Tensors = [broken] }, default));
            Reject(() => PhoneKernel.ValidateInputs(reverse, [.. input[..^1], broken], default));
        }
        Reject(() => PhoneKernel.ValidateInputs(reverse,
            [input[0], input[1], Raw<long>([1, 1, 1, 1]), input[3], alpha], default));
        Reject(() => PhoneKernel.ValidateInputs(reverse,
            [input[0], input[1], input[2], Raw<float>([float.NegativeInfinity, 0]), alpha], default));

        static CtcAlignment Alignment(CtcPort port) => new(port, 0, LossReduction.None, false, [3, 3], [2, 2]);
    }

    private async Task CheckChannelsAsync(bool signed)
    {
        var type = signed ? ScalarType.Int8 : ScalarType.UInt8;
        var program = new Region([new(type, [2, 2]), new(ScalarType.Float64, [2]), new(ScalarType.Int64, [2])],
            [new(new QuantizedTensorOperation(AffineFunction.ChannelFromStorage, signed, channelAxis: 0), [0, 1, 2]),
             new(new QuantizedTensorOperation(AffineFunction.ChannelScales, signed), [3]),
             new(new QuantizedTensorOperation(AffineFunction.ChannelZeroPoints, signed), [3])],
            [3, 4, 5], 4096);
        long[] zeros = signed ? [-2, 3] : [128, 131];
        double[] scales = [0.25000000001, 0.5];
        byte[][] data = [[0, 255, 12, 14], Raw<double>(scales), Raw<long>(zeros)];
        var actual = await RoundTripAsync(program, data);
        byte[] expected = new byte[program.Values[3].Bytes];
        for (int i = 0; i < 2; i++)
            new AffineParameters(scales[i], zeros[i], signed).Write(expected.AsSpan(i * AffineParameters.PrefixBytes));
        data[0].CopyTo(expected, 2 * AffineParameters.PrefixBytes);
        Check(actual.Tensors[0].SequenceEqual(expected) && actual.Tensors[1].SequenceEqual(data[1])
            && actual.Tensors[2].SequenceEqual(data[2]));

        // Consume an independent affine input, including a bad second channel.
        var storage = new Region([program.Values[3]],
            [new(new QuantizedTensorOperation(AffineFunction.Storage, signed), [0])], [1], 4096);
        Check((await RoundTripAsync(storage, [expected])).Tensors[0].SequenceEqual(data[0]));
        PhoneKernel.ValidateInputs(storage, PhoneProbeInputs.Create(storage, 0, true, default), default);
        foreach (var invalid in new[] { BitConverter.GetBytes(double.NaN), BitConverter.GetBytes(0d),
            BitConverter.GetBytes(double.MaxValue), BitConverter.GetBytes(-1d) })
        {
            var copy = expected.ToArray();
            invalid.CopyTo(copy, AffineParameters.PrefixBytes);
            Reject(() => PhoneKernel.Validate(copy, storage.Values[0], default));
        }
        BitConverter.GetBytes(signed ? 128L : -1L).CopyTo(expected, AffineParameters.PrefixBytes + sizeof(double));
        Reject(() => PhoneKernel.Validate(expected, storage.Values[0], default));
    }

    private async Task CheckCoordinatesAsync()
    {
        var graph = new Region([new(ScalarType.Float32, [2, 2]), new(ScalarType.Int64, [2, 1])],
            [new(new IndexedOperation(OperationKind.GatherND), [0, 1])], [2], 4096);
        var data = Raw<float>([1, 2, 3, 4]);
        var output = await RoundTripAsync(graph, [data, Raw<long>([1, 0])]);
        Check(output.Tensors[0].SequenceEqual(Raw<float>([3, 4, 1, 2])));
        Reject(() => PhoneKernel.ValidateInputs(graph, [data, Raw<long>([2, 0])], default));
    }

    private KernelCall Frame(Region source, byte[][] data)
    {
        byte[] bytes = PortableRegionGraph.Compile(source, ct);
        var received = PortableRegionGraph.Read(bytes, ct);
        var workload = PortableRegionGraph.Describe(source, bytes, ct);
        Check(workload.PortableProfile == WorkerEngineProfileDto.PortableRegionProfile);
        Check(received.Values.Length == source.Values.Length && received.Values.Zip(source.Values)
            .All(pair => pair.First.Matches(pair.Second)));
        return new KernelCall(bytes, received, data, Cpu, 128L << 20, 1 << 20, source.TensorBytes);
    }

    private Task<RegionResult> RoundTripAsync(Region source, byte[][] data) =>
        CheckCallAsync(Frame(source, data));

    private async Task<RegionResult> CheckCallAsync(KernelCall call)
    {
        var source = call.Region;
        call.Validate(ct);
        for (int i = 0; i < source.InputCount; i++)
            CheckHeader(source.Values[i], call.Inputs[i]);
        var result = await channel.ExecuteAsync(call, null, ct);
        call.ValidateResult(result, ct);
        for (int i = 0; i < source.Outputs.Length; i++)
            CheckHeader(source.Values[source.Outputs[i]], result.Tensors[i],
                source.HasVariableOutputs ? result.OutputDimensions[i].AsSpan() : default);
        Check(result.ObservedTarget == OrtRegionBackend.Cpu(1).Bind(source).Target);
        var impostor = new ExecutionTarget(Processor.Cpu,
            result.Target.Provider == "ManagedCpu" ? "CPUExecutionProvider" : "ManagedCpu");
        var forged = result with { Target = impostor, Attempts =
            [result.Attempts[0] with { Observed = impostor, Planned = impostor }] };
        Reject(() => call.ValidateResult(forged, ct));
        inspect?.Invoke(call, result);
        return result;
    }

    private static void CheckHeader(TensorSpec logical, byte[] payload, ReadOnlySpan<long> actual = default)
    {
        var physical = logical.PhysicalPort();
        var header = logical.VariableAxis.HasValue
            ? PortableRegionGraph.Header(logical, actual) : PortableRegionGraph.Header(logical);
        var (type, shape) = NumpyHeader.ReadHeader(header, 16);
        long[] decoded = Array.ConvertAll(shape, n => (long)n);
        Check(physical.CheckedBytes((ScalarType)type, decoded) == payload.Length);
        if (logical.VariableAxis.HasValue) Check(decoded.AsSpan().SequenceEqual(actual));
    }

    private static void CheckInvalidBuffers()
    {
        var finite = Enumerable.Range(0, 256).Where(i => (i & 127) != 127).Select(i => (byte)i).ToArray();
        PhoneKernel.Validate(finite, new(ScalarType.Float8E4M3FN, [254]), default);
        Reject(() => PhoneKernel.Validate([0, 0x7c], new(ScalarType.Float16, [1]), default));
        Reject(() => PhoneKernel.Validate(Raw<float>([1, float.NaN]), new(ScalarType.Complex64, [1]), default));
        Reject(() => PhoneKernel.Validate(Raw<float>([float.NegativeInfinity, 2]), new(ScalarType.Complex64, [1]), default));
        Reject(() => PhoneKernel.Validate(Raw<double>([double.PositiveInfinity]), new(ScalarType.Float64, [1]), default));
        Reject(() => PhoneKernel.Validate([0, 255], new(ScalarType.Bool, [2]), default));
        Reject(() => PhoneKernel.Validate([0, 0], new(ScalarType.Int32, [2]), default));
        var varying = new Region([new(ScalarType.Float32, [4])],
            [new(new DataSelection(OperationKind.NonZero), [0])], [1], 4096);
        PhoneKernel.RequireBudget(varying, 512L << 20, 1 << 20, 4096, 32);
        Reject(() => PhoneKernel.Validate(new byte[varying.Values[1].Bytes], varying.Values[1], default));
        var classification = new Region([new(ScalarType.Float32, [1])],
            [new(new TensorOperation(OperationKind.IsNaN), [0])], [1], 64);
        Check(!PhoneKernel.ValidateInputs(classification, [Raw<float>([float.NaN])], default));
        var shared = new Region([new(ScalarType.Float32, [1])],
            [new(new TensorOperation(OperationKind.IsNaN), [0]), new(new TensorOperation(OperationKind.Neg), [0])],
            [1, 2], 64);
        Reject(() => PhoneKernel.ValidateInputs(shared, [Raw<float>([float.NaN])], default));
        Reject(() => PhoneKernel.ValidateInputs(shared, [Raw<float>([float.PositiveInfinity])], default));
        var rank = new Region([new(ScalarType.Float32, Enumerable.Repeat(1L, RegionProgramLimits.Rank + 1).ToArray())],
            [new(new TensorOperation(OperationKind.Identity), [0])], [1], 64);
        Reject(() => PhoneKernel.RequireBudget(rank, 512L << 20, 1 << 20, 4096, 32));
        var scatter = new Region([new(ScalarType.Float32, [1, 2, 4]), new(ScalarType.Float32, [2, 3, 5])],
            [new(new TransposedConvolution(1, 1, false, [], [], [], []), [0, 1])], [2], 4096);
        long reserved = (64L << 20) + 6 * scatter.TensorBytes + 4 * 3 * 5 * sizeof(float);
        PhoneKernel.RequireBudget(scatter, reserved, 1 << 20, 4096, 32);
        Reject(() => PhoneKernel.RequireBudget(scatter, reserved - 1, 1 << 20, 4096, 32));
        try { PhoneKernel.Validate([0], new(ScalarType.UInt8, [1]), new(true)); }
        catch (OperationCanceledException) { return; }
        throw new InvalidDataException("Canceled tensor check continued.");
    }

    private static void CheckBoundReference()
    {
        var managed = new Region([new(ScalarType.Int32, [2])],
            [new(new TensorBitCast(ScalarType.Float32), [0])], [1], 4096);
        var factory = new CpuFactory();
        int qualified = 0;
        var selection = new PhoneAcceleration([new(Processor.Gpu, "unavailable")],
            (_, _) => { qualified++; return []; }, () => true);
        Check(managed.RequiresManaged && !PhoneAcceleration.CanAccelerate(managed));
        Check(selection.TryExecute(managed, [Raw<float>([3f, 4f])], new KernelLimits(1, true, false),
            default, factory) == null && factory.Binds == 0 && qualified == 0);
        int checks = 0;
        foreach (var phase in Enum.GetValues<RegionPhase>())
        {
            var graph = new Region([new(ScalarType.Float32, [2])],
                [new(new TensorOperation(OperationKind.Add), [0, 0])], [1], 4096) { Phase = phase };
            checks++;
            Check(selection.TryExecute(graph, [Raw<float>([3f, 4f])], new KernelLimits(1, true, false),
                default, factory) == null && factory.Binds == checks && qualified == checks);
        }
    }

    private sealed class CpuFactory : IRegionBackend
    {
        public ExecutionTarget Target => OrtRegionBackend.Cpu(1).Target;
        public int Binds;
        public IRegionBackend Bind(Region region)
        {
            Binds++;
            var cpu = OrtRegionBackend.Cpu(1).Bind(region);
            Check(cpu.Target.Provider == "ManagedCpu");
            return cpu;
        }
        public ICompiledRegion Compile(Region graph, CancellationToken token) =>
            throw new Exception("Unbound CPU reference used.");
    }

    private static byte[] Raw<T>(ReadOnlySpan<T> values) where T : unmanaged => MemoryMarshal.AsBytes(values).ToArray();

    private static void Reject(Action action) => Reject<InvalidDataException>(action);

    private static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Invalid mobile tensor or placement was accepted.");
    }

    private static void Check(bool success)
    {
        if (!success) throw new Exception("Mobile typed execution mismatch.");
    }
}
