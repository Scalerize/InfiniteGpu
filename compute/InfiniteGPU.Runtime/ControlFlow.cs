using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

/// <summary>A lazy branch or one bounded state recurrence. Bodies contain only verified tensor
/// operations. Formal arguments precede their immutable lexical capture slots in each body.</summary>
public sealed record ControlFlow : PortableOperation
{
    public TensorRegion Body { get; }
    public TensorRegion? Alternative { get; }
    public int Rounds { get; }
    public bool HasCondition { get; }
    public bool SingleBatch { get; }
    public bool Reverse { get; }
    public int Axis { get; }
    public int Arity { get; }
    internal long Workspace { get; }
    internal int Steps { get; }
    internal long Work { get; }

    public static bool Supports(OperationKind kind) => kind is OperationKind.If or OperationKind.Loop or OperationKind.Scan;

    public static ControlFlow Choice(TensorRegion yes, TensorRegion no) =>
        new(OperationKind.If, yes, no, 1, false, 0, false, false);

    public static ControlFlow Repeat(TensorRegion body, int rounds, bool condition) =>
        new(OperationKind.Loop, body, null, rounds, condition, 0, false, false);

    public static ControlFlow Fold(TensorRegion body, int rounds, int axis, bool reverse, bool singleBatch = false) =>
        new(OperationKind.Scan, body, null, rounds, false, axis, reverse, singleBatch);

    private ControlFlow(OperationKind kind, TensorRegion body, TensorRegion? alternative, int rounds,
        bool condition, int axis, bool reverse, bool singleBatch) : base(kind)
    {
        if (rounds is < 0 or > 4096 || axis is < 0 or >= 32 || singleBatch && axis != 0) throw Invalid();
        Body = body;
        Alternative = alternative;
        Rounds = rounds;
        HasCondition = condition;
        Axis = axis;
        Reverse = reverse;
        SingleBatch = singleBatch;
        Check(body, kind == OperationKind.Loop ? 2 : 1);
        var output = Result(body);
        Steps = body.Steps.Length;
        Workspace = body.TensorBytes;
        Work = RegionWork.Estimate(body);
        if (kind == OperationKind.If)
        {
            if (alternative == null) throw Invalid();
            Check(alternative, 1);
            if (!output.Matches(Result(alternative))) throw Invalid();
            Arity = 1 + body.InputCount + alternative.InputCount;
            Steps += alternative.Steps.Length;
            Workspace = checked(Workspace + alternative.TensorBytes);
            Work = Math.Max(Work, RegionWork.Estimate(alternative));
            return;
        }

        if (kind == OperationKind.Loop)
        {
            if (body.InputCount < 3 || body.Values[0] is not { Type: ScalarType.Int64, Dimensions.Length: 0 } ||
                !Predicate(body.Values[1]) || !Predicate(body.Values[body.Outputs[0]]) ||
                !output.Matches(body.Values[2])) throw Invalid();
            Arity = body.InputCount - 2 + (condition ? 1 : 0);
        }
        else
        {
            if (rounds == 0 || body.InputCount < 2 || !output.Matches(body.Values[0]) ||
                body.Values[1].Type != ScalarType.Float32) throw Invalid();
            Arity = body.InputCount;
        }
        Workspace = checked(Workspace + 2L * output.Bytes + sizeof(long) + sizeof(byte));
        if (singleBatch)
            // Squeeze can materialize both operands before a legacy, single-row scan.
            Workspace = checked(Workspace + output.Bytes + (long)body.Values[1].Bytes * rounds);
        Work = Work > long.MaxValue / Math.Max(1, rounds) ? long.MaxValue : Math.Max(1, Work * rounds);

        static void Check(TensorRegion region, int results)
        {
            // Exclude dynamic indexing, effects, and nested graphs. This guard also applies
            // to manually built controls, independently of any source-format validation.
            if (region.Phase != RegionPhase.Inference || region.Outputs.Length != results ||
                region.Outputs.Any(id => id < region.InputCount) || Result(region).Type != ScalarType.Float32 ||
                region.Steps.Any(step => step.Contract is { Effects: not OperatorEffects.None } ||
                    step.Operation is not TensorOperation { Kind: OperationKind.Identity or OperationKind.Neg or
                        OperationKind.Relu or OperationKind.Abs or OperationKind.Add or OperationKind.Sub or
                        OperationKind.Mul or OperationKind.MatMul or OperationKind.Greater or OperationKind.Less or
                        OperationKind.Equal or OperationKind.Not or OperationKind.And or OperationKind.Or }))
                throw Invalid();
        }
    }

    public override bool Accepts(int inputs) => inputs == Arity;

    internal TensorSpec Resolve(TensorSpec[] inputs)
    {
        if (Kind == OperationKind.If)
        {
            if (inputs[0] is not { Type: ScalarType.Bool, Bytes: 1 }) throw Invalid();
            Match(Body, 0, 1);
            Match(Alternative!, 0, 1 + Body.InputCount);
            return Result(Body);
        }
        if (Kind == OperationKind.Loop)
        {
            if (HasCondition && !Predicate(inputs[0])) throw Invalid();
            Match(Body, 2, HasCondition ? 1 : 0);
            return Result(Body);
        }
        var state = inputs[0];
        var sequence = inputs[1];
        var shape = sequence.Dimensions.AsSpan();
        if (SingleBatch)
        {
            if (state.Dimensions is not [1, ..] || shape is not [1, ..]) throw Invalid();
            state = new(state.Type, state.Dimensions.AsSpan(1..));
            shape = shape[1..];
        }
        if (sequence.Type != Body.Values[1].Type || !state.Matches(Body.Values[0]) ||
            Axis >= shape.Length || shape[Axis] != Rounds ||
            !Body.Values[1].Dimensions.AsSpan().SequenceEqual([.. shape[..Axis], .. shape[(Axis + 1)..]]))
            throw Invalid();
        Match(Body, 2, 2);
        return inputs[0];

        void Match(TensorRegion program, int start, int source)
        {
            for (int i = start; i < program.InputCount; i++)
                if (!inputs[source++].Matches(program.Values[i])) throw Invalid();
        }
    }

    private static bool Predicate(TensorSpec spec) => spec is { Type: ScalarType.Bool, Dimensions.Length: 0 };
    private static TensorSpec Result(TensorRegion body) => body.Values[body.Outputs[^1]];
    private static InvalidDataException Invalid() => new("Invalid control flow operands or unsupported body.");
}
