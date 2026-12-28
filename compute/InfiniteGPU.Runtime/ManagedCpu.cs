using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Bind verified CPU kernels before compilation. A native subprogram may run only on
/// the same CPU backend. Every segment is compiled before any of the user's inputs are read.</summary>
internal sealed class ManagedCpu(IRegionBackend? native, bool composite) : IRegionBackend
{
    internal static bool RequiresManaged(PortableOperation operation) =>
        ManagedArithmetic.Supports(operation) || ManagedLinearAlgebra.Supports(operation);

    internal static IRegionBackend Resolve(IRegionBackend source, TensorRegion region, bool allowVectors)
    {
        if (source.Target.Processor != Processor.Cpu) return source;
        if (!region.RequiresManaged && !allowVectors) return source;
        for (int i = 0; i < region.Steps.Length; i++)
        {
            if (Handles(region, i)) continue;
            return region.RequiresManaged ? new ManagedCpu(source, true) : source;
        }
        return new ManagedCpu(source, false);
    }

    private static bool Handles(TensorRegion region, int index) =>
        RequiresManaged(region.Steps[index].Operation) || ContiguousRows(region,index) || CpuVectors.Supports(region, index);

    // Keep dense row selection/assembly in a managed program. In particular
    // a recurrent import need not compile an ORT session for each time step.
    // A standalone native graph is never redirected for these copies.
    private static bool ContiguousRows(TensorRegion region, int index)
    {
        if (!region.RequiresManaged) return false;
        var step = region.Steps[index];
        var input = region.Values[step.Inputs[0]];
        if (input.Type != ScalarType.Float32 || input.VariableAxis != null) return false;
        return step.Operation is AxisOperation { Kind: OperationKind.Stack or OperationKind.Concat, Axis: 0 } ||
            step.Operation is SliceOperation { Axes: [0], Steps: [1], Starts: [>= 0], Ends: [> 0] } slice &&
            slice.Ends[0] <= input.Dimensions[0];
    }

    public ExecutionTarget Target { get; } = new(Processor.Cpu, composite ? "ManagedCpu+ORT" : "ManagedCpu");
    public bool SupportsVariableOutputs => composite && native?.SupportsVariableOutputs == true;
    public TrainingCapabilities Training => native?.Training ?? (TrainingCapabilities.Forward | TrainingCapabilities.Backward);
    public long RequiredBytes(TensorRegion region) => Math.Max(region.TensorBytes, native?.RequiredBytes(region) ?? 0);

    public ICompiledRegion Compile(TensorRegion region, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (native is { Target.Processor: not Processor.Cpu } || !TrainingPhasePolicy.AllowsRegion(this, region) ||
            RequiredBytes(region) > region.TensorBudget)
            throw new RegionUnavailableException(Target);
        var plan = new List<Segment>();
        try
        {
            int[]? last = null;
            for (int start = 0; start < region.Steps.Length;)
            {
                cancellation.ThrowIfCancellationRequested();
                if (Handles(region, start))
                {
                    var step = region.Steps[start];
                    if (step.Operation is MatrixRoutine cell && region.SharesQuantizedCell(start + 1))
                    {
                        plan.Add(new CellStep(cell,step,region,start));
                        start += 2;
                        continue;
                    }
                    if (step.Operation is MatrixRoutine { Tiled: true } tile && region.SharesSparseTile(start + 1))
                    {
                        int stop = start + 2;
                        while (region.SharesSparseTile(stop)) ++stop;
                        plan.Add(new TileStep(tile, step, region, start, stop - start));
                        start = stop;
                        continue;
                    }
                    if (step.Operation is Histogram grid && region.SharesGrid(start + 1))
                    {
                        int stop = start + 2;
                        while (region.SharesGrid(stop)) ++stop;
                        plan.Add(new GridStep(grid, step, region, start, stop - start));
                        start = stop;
                        continue;
                    }
                    if (step.Operation is QuantizationSearch search && region.SharesClipping(start + 1))
                    {
                        plan.Add(new ClippingStep(search, step.Inputs[0], region.InputCount + start));
                        start += 2;
                        continue;
                    }
                    if (ContiguousRows(region,start))
                    {
                        plan.Add(new RowCopy(step,region,start++));
                        continue;
                    }
                    if (CpuVectors.Supports(region, start))
                    {
                        last ??= RegionPlanner.LastUses(region);
                        plan.Add(new DenseStep(step, region, start++, last));
                        continue;
                    }
                    var run = ManagedArithmetic.Supports(step.Operation) ? (Kernel)ManagedArithmetic.Run :
                        ManagedLinearAlgebra.Run;
                    plan.Add(new LocalStep(step, region, start++, run));
                    continue;
                }

                if (!composite || native == null) throw new RegionUnavailableException(Target);
                int end = start + 1;
                while (end < region.Steps.Length && !Handles(region, end)) ++end;
                last ??= RegionPlanner.LastUses(region);
                var part = RegionPlanner.SliceOf(region, last, start, end, cancellation);
                if (part == null) throw new RegionUnavailableException(Target);
                plan.Add(CompileStep(native, part, cancellation));
                start = end;
            }
            return new Program(region, Target, [.. plan]);
        }
        catch (Exception error)
        {
            foreach (var segment in plan) segment.Dispose();
            if (error is RegionUnavailableException e && e.Target != Target)
                throw new RegionUnavailableException(Target, e, e.Reason);
            throw;
        }
    }

    // Keep an all-native CPU plan on its original provider. No segment can
    // consume user inputs before all sessions have compiled successfully.
    internal static ICompiledRegion CompileNative(IRegionBackend cpu, TensorRegion region,
        ImmutableArray<RegionPlanner.Slice> slices, CancellationToken ct)
    {
        if (cpu.Target.Processor != Processor.Cpu || region.RequiresManaged ||
            slices.Length is < 2 or > RegionPlanner.MaxParts)
            throw new RegionUnavailableException(cpu.Target);
        var plan = new List<Segment>(slices.Length);
        try
        {
            foreach (var slice in slices) plan.Add(CompileStep(cpu, slice, ct));
            return new Program(region, cpu.Target, [.. plan]);
        }
        catch
        {
            foreach (var segment in plan) segment.Dispose();
            throw;
        }
    }

    private static NativeStep CompileStep(IRegionBackend cpu, RegionPlanner.Slice part, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TrainingPhasePolicy.AllowsRegion(cpu, part.Program) || cpu.RequiredBytes(part.Program) > part.Program.TensorBudget ||
            part.Program.HasVariableOutputs && !cpu.SupportsVariableOutputs)
            throw new RegionUnavailableException(cpu.Target);
        return new NativeStep(part, cpu.Target, cpu.Compile(part.Program, ct));
    }

    private delegate void Kernel(PortableOperation operation, TensorSpec[] inputs, ReadOnlyMemory<byte>[] data,
        TensorSpec output, Memory<byte> result, CancellationToken token);

    private abstract class Segment : IDisposable
    {
        internal abstract void Execute(byte[][] values, ImmutableArray<long>[]? shapes, CancellationToken token);
        public virtual void Dispose() { }
    }

    private sealed class RowCopy(RegionStep step,TensorRegion region,int index) : Segment
    {
        private readonly int _slot = region.InputCount + index;
        private readonly int _bytes = region.Values[region.InputCount + index].Bytes;
        private readonly int _offset = step.Operation is SliceOperation slice
            ? checked((int)(slice.Starts[0] * (region.Values[step.Inputs[0]].Bytes /
                region.Values[step.Inputs[0]].Dimensions[0]))) : 0;

        internal override void Execute(byte[][] values, ImmutableArray<long>[]? shapes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Span<byte> destination = values[_slot] = new byte[_bytes];
            foreach (int slot in step.Inputs)
            {
                ReadOnlySpan<byte> source = values[slot];
                if (step.Operation is SliceOperation) source = source.Slice(_offset,_bytes);
                while (!source.IsEmpty)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(1 << 20,source.Length);
                    source[..count].CopyTo(destination);
                    source = source[count..];
                    destination = destination[count..];
                }
            }
            if (!destination.IsEmpty) throw new InvalidDataException("A contiguous row was not materialized.");
        }
    }

    private sealed class DenseStep(RegionStep step, TensorRegion region, int index, int[] last) : Segment
    {
        private readonly CpuVectorStep _step = new(step, region, index, last);

        internal override void Execute(byte[][] values, ImmutableArray<long>[]? shapes, CancellationToken token) =>
            _step.Execute(values, null, token);
    }

    private sealed class CellStep(MatrixRoutine cell, RegionStep step, TensorRegion region, int index) : Segment
    {
        private readonly MatrixLayout _layout = new(cell, step.Inputs.Select(id => region.Values[id]).ToArray());
        private readonly int _slot = region.InputCount + index;

        internal override void Execute(byte[][] values, ImmutableArray<long>[]? shapes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            ReadOnlyMemory<byte>[] inputs =
                [values[step.Inputs[0]], values[step.Inputs[1]], values[step.Inputs[2]], values[step.Inputs[3]]];
            var hidden = values[_slot] = new byte[_layout.Output.Bytes];
            var state = values[_slot + 1] = new byte[_layout.Output.Bytes];
            ManagedLinearAlgebra.CellGates(cell, _layout, inputs, hidden, token, state);
        }
    }

    private sealed class TileStep(MatrixRoutine tile, RegionStep step, TensorRegion region, int index, int count) : Segment
    {
        private readonly MatrixLayout _layout = new(tile, step.Inputs.Select(id => region.Values[id]).ToArray());
        private readonly int _slot = region.InputCount + index;

        internal override void Execute(byte[][] values, ImmutableArray<long>[]? shapes, CancellationToken token)
        {
            for (int i = 0; i < count; ++i) values[_slot + i] = new byte[region.Values[_slot + i].Bytes];
            ManagedLinearAlgebra.ApplyTiles(tile, _layout, region.Values[step.Inputs[0]].Type, values[step.Inputs[0]],
                step.Inputs.Length == 2 ? values[step.Inputs[1]] : default, values[_slot],
                values.AsSpan(_slot + 1, count - 1), token);
        }
    }

    private sealed class GridStep(Histogram grid, RegionStep step, TensorRegion region, int index, int count) : Segment
    {
        private readonly TensorSpec[] _inputs = step.Inputs.Select(id => region.Values[id]).ToArray();
        private readonly int _slot = region.InputCount + index;

        internal override void Execute(byte[][] values, ImmutableArray<long>[]? shapes, CancellationToken token)
        {
            var data = new ReadOnlyMemory<byte>[step.Inputs.Length];
            for (int i = 0; i < data.Length; ++i) data[i] = values[step.Inputs[i]];
            for (int i = 0; i < count; ++i) values[_slot + i] = new byte[region.Values[_slot + i].Bytes];
            ManagedArithmetic.AccumulateHistogram(grid, _inputs, data, region.Values[_slot], values[_slot], token,
                values.AsSpan(_slot + 1, count - 1));
        }
    }

    private sealed class ClippingStep(QuantizationSearch search, int source, int first) : Segment
    {
        internal override void Execute(byte[][] values, ImmutableArray<long>[]? shapes, CancellationToken token)
        {
            var pair = QuantizationBounds.Find(search, values[source], token);
            values[first] = BitConverter.GetBytes(pair.High);
            values[first + 1] = BitConverter.GetBytes(pair.Low);
        }
    }

    private sealed class LocalStep(RegionStep step, TensorRegion program, int index, Kernel run) : Segment
    {
        private readonly TensorSpec[] _inputs = step.Inputs.Select(id => program.Values[id]).ToArray();
        private readonly int _slot = program.InputCount + index;
        private readonly TensorSpec _output = program.Values[program.InputCount + index];

        internal override void Execute(byte[][] values, ImmutableArray<long>[]? shapes, CancellationToken token)
        {
            var data = new ReadOnlyMemory<byte>[step.Inputs.Length];
            for (int i = 0; i < data.Length; ++i) data[i] = values[step.Inputs[i]];
            byte[] result = new byte[_output.Bytes];
            run(step.Operation, _inputs, data, _output, result, token);
            values[_slot] = result;
        }
    }

    private sealed class NativeStep(RegionPlanner.Slice part, ExecutionTarget target, ICompiledRegion program) : Segment
    {
        public override void Dispose() => program.Dispose();

        internal override void Execute(byte[][] values, ImmutableArray<long>[]? shapes, CancellationToken token)
        {
            var data = new byte[part.Inputs.Length][];
            for (int i = 0; i < data.Length; ++i) data[i] = values[part.Inputs[i]];
            var results = part.Program.RunChecked(program, data, token, out var dimensions);
            if (program.ObservedTarget != target || results.Length != part.Outputs.Length)
                throw new InvalidDataException("Unverified CPU subprogram.");
            for (int i = 0; i < results.Length; ++i)
            {
                if (!dimensions.IsEmpty) shapes![part.Outputs[i]] = dimensions[i];
                values[part.Outputs[i]] = results[i];
            }
        }
    }

    private sealed class Program(TensorRegion region, ExecutionTarget target, ImmutableArray<Segment> steps)
        : ICompiledRegion
    {
        private bool _disposed;
        public ExecutionTarget? ObservedTarget { get; private set; }

        public ImmutableArray<byte[]> Run(IReadOnlyList<byte[]> inputs, CancellationToken cancellation) =>
            RunWithDimensions(inputs, cancellation, out _);

        public ImmutableArray<byte[]> RunWithDimensions(IReadOnlyList<byte[]> inputs, CancellationToken cancellation,
            out ImmutableArray<ImmutableArray<long>> dimensions)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ObservedTarget = null;
            var shapes = region.HasVariableOutputs ? new ImmutableArray<long>[region.Values.Length] : null;
            cancellation.ThrowIfCancellationRequested();
            if (inputs.Count != region.InputCount) throw new InvalidDataException("Incorrect input arity.");
            var values = new byte[region.Values.Length][];
            for (int i = 0; i < inputs.Count; ++i)
            {
                if (inputs[i].Length != region.Values[i].Bytes) throw new InvalidDataException("Invalid input extent.");
                values[i] = inputs[i];
            }
            region.ValidateIndexedInputs(inputs, cancellation);
            foreach (var step in steps)
            {
                cancellation.ThrowIfCancellationRequested();
                step.Execute(values, shapes, cancellation);
            }
            cancellation.ThrowIfCancellationRequested();
            var results = ImmutableArray.CreateBuilder<byte[]>(region.Outputs.Length);
            foreach (int i in region.Outputs) results.Add(values[i]);
            dimensions = shapes == null ? [] : [.. region.Outputs.Select(id =>
                region.Values[id].VariableAxis == null ? region.Values[id].Dimensions : shapes[id])];
            ObservedTarget = target;
            return results.MoveToImmutable();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var step in steps) step.Dispose();
        }
    }
}
