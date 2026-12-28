using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>Shape constraints and admission costs for dense, stepped and variable-length sequences.</summary>
public readonly record struct RecurrentExecution
{
    public RecurrentGeometry Geometry { get; }
    public TensorSpec Output { get; }
    public long Workspace { get; }
    public long ExpandedWorkspace { get; }
    public long Work { get; }
    public long Products { get; }

    public RecurrentExecution(RecurrentLayer op, TensorSpec[] inputs)
    {
        if (!op.Accepts(inputs.Length)) throw Invalid();
        long rounded = 0;
        bool packed = op.Layout == RecurrentLayout.Packed;
        bool cell = op.Layout == RecurrentLayout.Cell;
        bool grouped = op.Layout == RecurrentLayout.Grouped;
        int layers = op.Layers, directions = op.Directions;
        long width = op.HiddenSize, rows = op.Gates * width;
        long matrixBytes = 0;
        for (int i = 0; i < inputs.Length; ++i)
        {
            var type = i != op.LengthInput ? ScalarType.Float32 : packed ? ScalarType.Int64 : ScalarType.Int32;
            if (inputs[i].Type != type) throw Invalid();
        }
        var x = inputs[0].Dimensions;
        if (grouped)
        {
            var g = RecurrentGeometry.Grouped(op.Kind, width, directions, op.BatchFirst,
                x.AsSpan(), inputs[1].Dimensions.AsSpan(), inputs[2].Dimensions.AsSpan());
            var state = g.GroupedState(op.BatchFirst);
            int i = 3;
            if (op.Ports.Bias) Match(inputs[i++], [directions, 2 * rows]);
            if (op.Ports.Lengths) Match(inputs[i++], [g.Batch]);
            if (op.Ports.Hidden) Match(inputs[i++], state);
            if (op.Ports.Cell) Match(inputs[i++], state);
            if (op.Ports.Peepholes) Match(inputs[i], [directions, 3 * width]);
            Geometry = g;
            Output = new(ScalarType.Float32, op.Output == RecurrentOutput.Sequence ? g.GroupedSequence(op.BatchFirst) : state);
        }
        else
        {
            int stateIndex = packed ? 2 : 1;
            var hidden = inputs[stateIndex].Dimensions;
            if (x.Length != (cell || packed ? 2 : 3) || hidden.Length != (cell ? 2 : 3) ||
                packed && inputs[1].Dimensions.Length != 1) throw Invalid();
            long steps = cell ? 1 : packed ? inputs[1].Dimensions[0] : x[op.BatchFirst ? 1 : 0];
            long batch = packed ? hidden[1] : x[cell || op.BatchFirst ? 0 : 1];
            if (packed && (x[0] < steps + batch - 1 || x[0] > steps * batch)) throw Invalid();
            Geometry = new(steps, batch, x[^1], width, directions);
            long[] state = cell ? [batch, width] : [layers * directions, batch, width];
            for (int i = 0; i < op.States; ++i) Match(inputs[stateIndex + i], state);
            int port = stateIndex + op.States;
            int first = port;
            for (int layer = 0; layer < layers; ++layer)
            for (int d = 0; d < directions; ++d)
            {
                if (op.HalfWeights) rounded += (long)inputs[port].Bytes + inputs[port + 1].Bytes;
                Match(inputs[port++], [rows, layer == 0 ? x[^1] : directions * width]);
                Match(inputs[port++], [rows, width]);
                if (!op.Ports.Bias) continue;
                Match(inputs[port++], [rows]);
                Match(inputs[port++], [rows]);
            }
            for (int i = first; i < inputs.Length; i++) matrixBytes += inputs[i].Bytes;
            Output = new(ScalarType.Float32, op.Output != RecurrentOutput.Sequence ? state :
                packed ? [x[0], directions * width] : [x[0], x[1], directions * width]);
        }

        // Include padding even when the caller supplied a packed sequence. Gate permutations,
        // concatenated state, layout transforms and padding are internal to the compiled graph.
        checked
        {
            long frames = Geometry.Frames, count = Geometry.Batch * frames;
            long sequence = count * directions * width;
            long states = Geometry.Batch * directions * width;
            long features = count * Geometry.Features;
            if (features > int.MaxValue / sizeof(float) || sequence > int.MaxValue / (op.Gates * sizeof(float)))
                throw Invalid();
            long projection = 2 * op.Gates * (Geometry.Features + width);
            long repeated = (layers - 1L) * 2 * op.Gates * (directions * width + width);
            Products = sequence * (projection + repeated);
            Work = Products + sequence * layers * (op.Gates * 6L + op.States) + 2 * rounded / sizeof(float);
            long conversion = rounded + rounded / 2;
            long workspace = layers * ((op.Gates + 4) * sequence + (op.Gates + 4 * op.States) * states);
            if (packed || op.BatchFirst) workspace += 2 * features;
            // The packed row map uses a bounded prefix scan and binary search.
            long rounds = packed && frames > 1 ? System.Numerics.BitOperations.Log2((ulong)(frames - 1)) + 1L : 0;
            Workspace = sizeof(float) * workspace + 4 * matrixBytes + conversion +
                (packed ? (96 + 32 * rounds) * count + 32 * (frames + Geometry.Batch) : 0) +
                (grouped ? 0 : layers * directions * 1024L);
            // Separate from the native path: a small CPU program may fit even when expansion
            // would exceed the assignment. Count unfused gates, both matrix views and masks.
            long matrixValues = grouped ? inputs.Skip(1).Sum(spec => (long)spec.Bytes) : matrixBytes;
            long tensors = op.Kind == OperationKind.RNN ? 20 : 56;
            ExpandedWorkspace = 3 * matrixValues + conversion + layers * (sizeof(float) * tensors * sequence +
                directions * (1024 + 128 * frames));
        }

        static void Match(TensorSpec spec, ReadOnlySpan<long> expected)
        {
            if (!spec.Dimensions.AsSpan().SequenceEqual(expected)) throw Invalid();
        }
    }

    private static InvalidDataException Invalid() => new("Incompatible recurrent input, state or weights.");
}

public sealed partial class TensorRegion
{
    // Adjacent projections denote one execution only when both the descriptor and every input match.
    public bool SharesRecurrent(int step) =>
        step > 0 && step < Steps.Length &&
        Steps[step].Operation is RecurrentLayer current &&
        Steps[step - 1].Operation is RecurrentLayer previous &&
        current.Output > previous.Output && current.Kind == previous.Kind && current.Layout == previous.Layout &&
        current.Select(previous.Output) == previous &&
        Steps[step - 1].Inputs.AsSpan().SequenceEqual(Steps[step].Inputs.AsSpan());

    private readonly record struct SequenceBounds(int Slot, long Frames, long Batch, long Rows, bool Wide = false)
    {
        internal void Check(IRegionInputs inputs, CancellationToken ct)
        {
            if ((uint)Slot >= inputs.Count) throw Invalid();
            var data = inputs[Slot];
            if (Rows == 0)
            {
                if (data.Length != Batch * (Wide ? sizeof(long) : sizeof(int))) throw Invalid();
                var narrow = MemoryMarshal.Cast<byte, int>(data);
                var wide = MemoryMarshal.Cast<byte, long>(data);
                for (int i = 0; i < Batch; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    long length = Wide ? wide[i] : narrow[i];
                    if (length < 0 || length > Frames) throw Invalid();
                }
            }
            else
            {
                if (data.Length != Frames * sizeof(long)) throw Invalid();
                var active = MemoryMarshal.Cast<byte, long>(data);
                long remaining = Rows, previous = Batch;
                if (active[0] != Batch) throw Invalid();
                for (int i = 0; i < active.Length; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    long n = active[i];
                    if (n < 1 || n > previous || n > remaining) throw Invalid();
                    remaining -= n;
                    previous = n;
                }
                if (remaining != 0) throw Invalid();
            }

            static InvalidDataException Invalid() => new("Invalid sequence lengths or active batch sizes.");
        }
    }

    private readonly SequenceBounds[] _sequenceBounds;
}
