using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using InfiniteGPU.Runtime.OnnxRuntime;

namespace InfiniteGPU.MobileProvider;

/// <summary>Scalar execution rights only. A model or its tensor data cannot grant additional access.</summary>
internal readonly record struct KernelLimits(int Threads, bool Gpu, bool Npu)
{
    internal static KernelLimits For(HardwareCapabilitiesDto offer, AutomaticOnnxDto? grant)
    {
        var targets = WorkerAccelerators.For(offer);
        if (!targets.Optional) return new(offer.CpuCoreCount, false, false);
        return new(offer.CpuCoreCount, targets.Gpu && grant?.Gpu == true, targets.Npu && grant?.Npu == true);
    }

    internal bool Permits(Processor processor) => processor switch
    {
        Processor.Cpu => true, Processor.Gpu => Gpu, Processor.Npu => Npu, _ => false
    };
}

/// <summary>Runs validated IR and raw arrays. No URLs, HTTP client, storage paths, account or WebView.</summary>
internal static class PhoneKernel
{
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);
    private static readonly Lock Gate = new();
    private static object? _active;
    private static bool _draining;
    internal static bool Draining { get { lock (Gate) return _draining; } }

    // Conservative guard for host copies, staging and im2col. Third-party native allocators are not a hard quota.
    internal static long ConvolutionScratch(TensorRegion graph)
    {
        long peak = 0;
        for (int i = 0; i < graph.Steps.Length; i++)
        {
            var step = graph.Steps[i];
            if (step.Operation is not Compute.Operators.ConvolutionOperation) continue;
            var filter = graph.Values[step.Inputs[1]];
            // im2col for a forward convolution spans output positions. The transposed
            // operation scatters an equally sized filter row from every input position.
            int grid = step.Operation is Compute.Operators.TransposedConvolution
                ? step.Inputs[0] : graph.InputCount + i;
            long positions = graph.Values[grid].Bytes / sizeof(float) / filter.Dimensions[0];
            peak = Math.Max(peak, checked(positions * (filter.Bytes / filter.Dimensions[0])));
        }
        return peak;
    }

    internal static void RequireBudget(TensorRegion graph, long ram, long transfer, long? tensorLimit, int graphBytes)
    {
        RequirePortable(graph);
        long bytes = graph.TensorBytes;
        if (graphBytes is <= 0 or > PortableRegionGraph.MaximumGraphBytes || tensorLimit < bytes ||
            checked((64L << 20) + 6 * bytes + ConvolutionScratch(graph)) > ram)
            throw new InvalidDataException("Region exceeds memory or work limits.");
        long wire = graphBytes;
        for (int i = 0; i < graph.InputCount; i++) wire = checked(wire + Npy(graph.Values[i]));
        foreach (int i in graph.Outputs) wire = checked(wire + Npy(graph.Values[i]));
        if (wire > transfer) throw new InvalidDataException("Region exceeds the transfer allowance.");

        static long Npy(TensorSpec spec) => spec.Bytes + PortableRegionGraph.Header(spec).LongLength;
    }

    private static void RequirePortable(TensorRegion graph)
    {
        if (graph.InputCount > PortableRegionGraph.MaximumPorts || graph.Outputs.Length > PortableRegionGraph.MaximumPorts ||
            graph.Values.Any(static spec => spec.Dimensions.Length > RegionProgramLimits.Rank) ||
            !RegionProgramLimits.Fits(RegionWork.Estimate(graph), graph.TensorBytes, graph.Steps.Length))
            throw new InvalidDataException("Region exceeds the portable profile.");
        graph.ValidateReachability();
    }

    internal static bool ValidateInputs(TensorRegion graph, byte[][] data, CancellationToken ct)
    {
        if (data.Length != graph.InputCount) throw new InvalidDataException();
        bool finite = true;
        for (int i = 0; i < data.Length; i++)
            finite &= ValidatePayload(data[i], graph.Values[i], ct, graph, i);
        graph.ValidateIndexedInputs(data, ct);
        foreach (var step in graph.Steps)
            if (step.Operation is CtcAlignment { Port: CtcPort.Gradient } gradient &&
                step.Inputs[^1] < graph.InputCount)
                ValidateAlignment(graph, step, gradient, data, data[step.Inputs[^1]], ct);
        return finite;
    }

    internal static Task<RegionResult> ExecuteAsync(TensorRegion graph, byte[][] data, KernelLimits policy,
        PhoneAcceleration? acceleration, CancellationToken ct) => RunOnceAsync(token =>
    {
        if (policy.Threads is < 1 or > 4 || policy.Threads > Environment.ProcessorCount) throw new InvalidDataException();
        RequirePortable(graph);
        var cpu = OrtRegionBackend.Cpu(policy.Threads);
        if (!TrainingPhasePolicy.AllowsRegion(cpu.Bind(graph), graph))
            throw new InvalidDataException("Unqualified CPU phase.");
        bool finite = ValidateInputs(graph, data, token);
        // The accelerator's numerical probes cover finite inputs only.
        var result = (finite ? acceleration?.TryExecute(graph, data, policy, token) : null) ??
            new RegionRuntime([cpu]).Execute(graph, data, new(Processor.Cpu, false), token);
        token.ThrowIfCancellationRequested();
        if (result.ObservedTarget != result.Target || !policy.Permits(result.Target.Processor) ||
            result.Tensors.Length != graph.Outputs.Length)
            throw new InvalidDataException("Invalid placement or result.");
        // Check every output before allowing even the first upload.
        ValidateOutputs(graph, data, result, token);
        return result;
    }, ct, Deadline);

    internal static void ValidateOutputs(TensorRegion graph, byte[][] inputs, RegionResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!graph.HasVariableOutputs && !result.OutputDimensions.IsDefaultOrEmpty)
            throw new InvalidDataException("Unexpected variable output metadata.");
        graph.ValidateOutputs(inputs, result.Tensors, result.OutputDimensions);
        for (int i = 0; i < result.Tensors.Length; i++)
        {
            int slot = graph.Outputs[i];
            var spec = graph.Values[slot];
            if (slot >= graph.InputCount)
            {
                var step = graph.Steps[slot - graph.InputCount];
                if (step.Operation is CtcAlignment { Port: CtcPort.LogAlpha } alignment)
                {
                    ValidateAlignment(graph, step, alignment, inputs, result.Tensors[i], ct);
                    continue;
                }
                if (step.Operation is GradientScale { Stage: GradientScaleStage.Unscale } &&
                    step.Inputs[0] < inputs.Length && step.Inputs[1] < inputs.Length)
                {
                    ValidateUnscaled(inputs[step.Inputs[0]], inputs[step.Inputs[1]], result.Tensors[i], ct);
                    continue;
                }
            }
            ValidatePayload(result.Tensors[i], spec, ct, null, -1,
                graph.HasVariableOutputs ? result.OutputDimensions[i].AsSpan() : default);
        }
    }

    internal static void Validate(byte[] data, TensorSpec expected, CancellationToken ct) =>
        ValidatePayload(data, expected, ct, null, -1);

    // AMP keeps the original NaN / signed infinity in the same gradient lane.
    // Neither an invalid factor nor an unrelated non-finite result may use this exception.
    private static void ValidateUnscaled(byte[] gradients, byte[] scale, byte[] output, CancellationToken ct)
    {
        float factor = BitConverter.ToSingle(scale);
        if (!(factor > 0) || !float.IsFinite(factor) || gradients.Length != output.Length)
            throw new InvalidDataException("Invalid gradient scale or size.");
        var source = MemoryMarshal.Cast<byte, float>(gradients);
        var values = MemoryMarshal.Cast<byte, float>(output);
        for (int i = 0; i < values.Length; i++)
        {
            if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
            if (float.IsFinite(source[i]) ? !float.IsFinite(values[i]) : !source[i].Equals(values[i]))
                throw new InvalidDataException("Unexpected non-finite gradient.");
        }
    }

    // A dense CTC table contains -Infinity precisely where no path can arrive yet.
    // With finite scores every earlier state remains reachable by staying there.
    private static void ValidateAlignment(TensorRegion graph, RegionStep step, CtcAlignment op,
        byte[][] inputs, byte[] table, CancellationToken ct)
    {
        int scores = op.Gradient ? 1 : 0;
        int labels = step.Inputs[scores + 1];
        if (labels >= graph.InputCount || graph.Values[labels].Dimensions is not [var rows, var width] ||
            graph.Values[step.Inputs[scores]].Dimensions is not [var time, _, var classes] ||
            inputs[labels].Length != graph.Values[labels].Bytes ||
            table.LongLength != rows * time * (2 * width + 1) * sizeof(float))
            throw new InvalidDataException("Cannot verify the CTC table against the original labels.");
        var targets = MemoryMarshal.Cast<byte, long>(inputs[labels]);
        var cells = MemoryMarshal.Cast<byte, float>(table);
        int states = checked(2 * (int)width + 1);
        for (int batch = 0; batch < rows; batch++)
        {
            var row = targets.Slice(batch * (int)width, (int)width);
            if (row.ContainsAnyExceptInRange(0L, classes - 1) || row.Contains((long)op.Blank))
                throw new InvalidDataException("Invalid CTC label.");
            int last = 0;
            for (int t = 0; t < time; t++)
            {
                ct.ThrowIfCancellationRequested();
                // Skip an intervening blank only when the next label is different.
                if ((last & 1) != 0 && last + 2 < states && row[last / 2] != row[last / 2 + 1]) last += 2;
                else if (last + 1 < states) last++;
                for (int i = 0; i < states; i++)
                    if (i <= last ? !float.IsFinite(cells[i]) : !float.IsNegativeInfinity(cells[i]))
                        throw new InvalidDataException("Invalid CTC state.");
                cells = cells[states..];
            }
        }
    }

    private static bool ValidatePayload(byte[] data, TensorSpec expected, CancellationToken ct,
        TensorRegion? graph, int input, ReadOnlySpan<long> dimensions = default)
    {
        ct.ThrowIfCancellationRequested();
        int bytes = expected.VariableAxis.HasValue ? expected.CheckedBytes(expected.Type, dimensions) : expected.Bytes;
        if (data == null || data.Length != bytes)
            throw new InvalidDataException("Invalid tensor length.");
        if (expected.IsAffineQuantized)
        {
            AffineParameters.Validate(data, expected.ParameterCount, expected.Type == ScalarType.Int8, ct);
            return true;
        }
        switch (expected.Type)
        {
            case ScalarType.Bool:
                if (data.AsSpan().ContainsAnyExcept((byte)0, (byte)1))
                    throw new InvalidDataException("Invalid Boolean tensor.");
                break;
            case ScalarType.Float32 when graph != null:
                // Only an input with entirely compatible consumers may carry special
                // IEEE values. Never relax checks on scales, coordinates or results.
                var special = SpecialValues.None;
                var values = MemoryMarshal.Cast<byte, float>(data);
                for (int i = 0; i < values.Length; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    float value = values[i];
                    if (!float.IsFinite(value)) special |= float.IsNaN(value) ? SpecialValues.NaN :
                        float.IsNegative(value) ? SpecialValues.NegativeInfinity : SpecialValues.PositiveInfinity;
                }
                if (special == SpecialValues.None) return true;
                if ((special & ~Permitted(graph, input)) != 0)
                    throw new InvalidDataException("This input requires finite floating-point values.");
                return false;
            case ScalarType.Float32:
            case ScalarType.Complex64: // Real and imaginary components are interleaved FP32 values.
                RequireFinite<float>(data, ct);
                break;
            case ScalarType.Float64:
                RequireFinite<double>(data, ct);
                break;
            case ScalarType.Float16:
                RequireFinite<Half>(data, ct);
                break;
            case ScalarType.Float8E4M3FN:
                // Both signed NaNs are reserved. Exponent 15 otherwise includes finite values up to 448.
                if (data.AsSpan().IndexOfAny((byte)0x7f, (byte)0xff) >= 0)
                    throw new InvalidDataException("Non-finite E4M3FN operand.");
                break;
            case ScalarType.BFloat16:
                var words = MemoryMarshal.Cast<byte, ushort>(data);
                for (int i = 0; i < words.Length; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    if ((words[i] & 0x7f80) == 0x7f80)
                        throw new InvalidDataException("Non-finite BF16 tensor.");
                }
                break;
            case ScalarType.Int16 when graph == null:
                // Only CUTLASS selection metadata may use this type. Each nibble
                // encodes two strictly increasing column positions in a group of four.
                for (int i = 0; i < data.Length; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    int bits = data[i];
                    if ((bits & 3) >= ((bits >> 2) & 3) || ((bits >> 4) & 3) >= (bits >> 6))
                        throw new InvalidDataException("Invalid 2:4 tile metadata.");
                }
                break;
            case ScalarType.Int8 or ScalarType.UInt8 or ScalarType.Int32 or ScalarType.Int64 or ScalarType.UInt64:
                break;
            default:
                throw new InvalidDataException("Unsupported tensor type.");
        }
        return true;

        static void RequireFinite<T>(ReadOnlySpan<byte> raw, CancellationToken token)
            where T : unmanaged, IFloatingPointIeee754<T>
        {
            var values = MemoryMarshal.Cast<byte, T>(raw);
            for (int i = 0; i < values.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (!T.IsFinite(values[i])) throw new InvalidDataException("Non-finite tensor.");
            }
        }
    }

    [Flags]
    private enum SpecialValues { None = 0, NaN = 1, PositiveInfinity = 2, NegativeInfinity = 4, All = 7 }

    private static SpecialValues Permitted(TensorRegion graph, int input)
    {
        var allowed = SpecialValues.All;
        bool used = false;
        foreach (var step in graph.Steps)
            for (int slot = 0; slot < step.Inputs.Length; slot++)
            {
                if (step.Inputs[slot] != input) continue;
                used = true;
                allowed &= step.Operation.Kind switch
                {
                    OperationKind.IsNaN or OperationKind.IsInf or OperationKind.IsFinite or
                    OperationKind.NumericMask or OperationKind.ReplaceNonFinite or OperationKind.IsIn or
                    OperationKind.ReduceAll or OperationKind.ReduceAny => SpecialValues.All,
                    OperationKind.SearchSorted when slot == 1 => SpecialValues.All,
                    OperationKind.NaNSum or OperationKind.NaNMean => SpecialValues.NaN,
                    OperationKind.OrderStatistics when step.Operation is OrderStatistic { IgnoreNaN: true } => SpecialValues.NaN,
                    OperationKind.Quantile when slot == 0 && step.Operation is TensorQuantile { IgnoreNaN: true } => SpecialValues.NaN,
                    OperationKind.SafeSoftmax when slot == 0 => SpecialValues.NegativeInfinity,
                    OperationKind.GradientScale when step.Operation is GradientScale
                        { Stage: GradientScaleStage.Overflow or GradientScaleStage.Unscale }
                        && slot < step.Inputs.Length - 1 => SpecialValues.All,
                    OperationKind.CtcGradient when step.Operation is CtcAlignment { Port: CtcPort.Gradient }
                        && slot == step.Inputs.Length - 1 => SpecialValues.NegativeInfinity,
                    _ => SpecialValues.None
                };
            }
        return used ? allowed : SpecialValues.None;
    }

    /// <summary>Never dispose a running driver's buffers or admit a replacement while it still owns them.
    /// On cancellation the lease is released even if the native caller has not yet returned.</summary>
    internal static async Task<T> RunOnceAsync<T>(Func<CancellationToken, T> operation, CancellationToken ct, TimeSpan timeout)
    {
        ct.ThrowIfCancellationRequested();
        var scope = CancellationTokenSource.CreateLinkedTokenSource(ct);
        scope.CancelAfter(timeout);
        lock (Gate)
        {
            if (_active != null)
            {
                scope.Dispose();
                throw new InvalidOperationException("The CPU or driver is still in use.");
            }
            _active = scope;
        }
        var task = Task.Run(() =>
        {
            try
            {
                scope.Token.ThrowIfCancellationRequested();
                return operation(scope.Token);
            }
            finally
            {
                lock (Gate) { _active = null; _draining = false; }
            }
        });
        try
        {
            var result = await task.WaitAsync(scope.Token).ConfigureAwait(false);
            scope.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (OperationCanceledException) when (scope.IsCancellationRequested)
        {
            lock (Gate) if (ReferenceEquals(scope, _active)) _draining = true;
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException("The mobile computation exceeded its deadline.");
        }
        finally
        {
            _ = task.ContinueWith(finished =>
            {
                _ = finished.Exception;
                scope.Dispose();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }
}
