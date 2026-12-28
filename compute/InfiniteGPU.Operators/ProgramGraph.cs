namespace InfiniteGPU.Compute.Operators;

public enum ValueRole { Input, Parameter, Buffer, Constant, Intermediate, State, Output, Gradient }
public sealed record ProgramOrigin(string Source, string Revision, string Runtime, string? Digest = null);

/// <summary>Adapters retain their native tensor metadata. Analysis uses stable IDs, never tensor payloads.</summary>
public interface IProgramValue
{
    int Id { get; }
    string Name { get; }
    long Bytes { get; }
    int Producer { get; }
    bool PublicOutput { get; }
    bool CanTransfer { get; }
    ValueRole Role { get; }
    ValueShape? Shape { get; }
}

public interface IProgramStep<TValue> where TValue : IProgramValue
{
    OperatorKey Operator { get; }
    int SourceIndex { get; }
    OperationContract? Contract { get; }
    PortableOperation? Semantics { get; }
    TValue[] Inputs { get; }
    TValue[] Outputs { get; }
    bool IsWeightPreparation { get; }
}

public sealed record ProgramValue(int Id, string Name, long Bytes, int Producer,
    ValueRole Role, ValueShape? Shape = null, bool PublicOutput = false, bool CanTransfer = true,
    StorageView? Storage = null) : IProgramValue
{
    internal void ValidateLayout()
    {
        if (!Enum.IsDefined(Role) || Shape is { Axes.Length: > 64 }) throw new InvalidDataException("Invalid tensor.");
        if (Storage == null) return;
        if (Shape == null) throw new InvalidDataException("A storage view requires a concrete shape.");
        Span<long> dimensions = stackalloc long[Shape.Axes.Length];
        for (int i = 0; i < dimensions.Length; ++i)
            dimensions[i] = Shape.Axes[i].Size ?? throw new InvalidDataException("Unbound storage dimension.");
        if (Storage.Validate(Shape.Element, dimensions, long.MaxValue) != Bytes)
            throw new InvalidDataException("Tensor payload length does not match its shape.");
    }
}

public sealed record ProgramStep(OperatorKey Operator, ProgramValue[] Inputs, ProgramValue[] Outputs,
    bool IsWeightPreparation = false) : IProgramStep<ProgramValue>
{
    // The source contract can describe a mutation even when a proven private write
    // was lowered to a pure operation. Preserve both facts for the caller.
    public int SourceIndex { get; init; } = -1;
    public OperationContract? Contract { get; init; }
    public PortableOperation? Semantics { get; init; }
}

/// <summary>Physical order and lifetimes are independent of the source's logical operation order.</summary>
public sealed record ProgramSchedule(int[] Order, int[] Producer, int[] LastUse, bool[] CanCut)
{
    public const int Version = 2;

    public static ProgramSchedule Analyze<TStep, TValue>(TStep[] nodes, IEnumerable<TValue> values,
        int valueCount, CancellationToken ct) where TStep : IProgramStep<TValue> where TValue : IProgramValue
    {
        ct.ThrowIfCancellationRequested();
        int n = nodes.Length;
        var group = new int[n];
        var cuts = new bool[n + 1];
        cuts[0] = cuts[n] = true;
        var producer = new int[valueCount];
        var last = new int[valueCount];
        var byId = new TValue[valueCount];
        Array.Fill(producer, int.MinValue);
        foreach (var value in values)
        {
            if ((uint)value.Id >= valueCount || producer[value.Id] != int.MinValue ||
                string.IsNullOrEmpty(value.Name) || value.Bytes < 0 || value.Producer < -2 || value.Producer >= n)
                throw Invalid();
            if (value is ProgramValue bound) bound.ValidateLayout();
            producer[value.Id] = value.Producer;
            last[value.Id] = value.PublicOutput ? n : 0;
            byId[value.Id] = value;
        }
        if (producer.AsSpan().Contains(int.MinValue))
            throw new InvalidOperationException("The graph has an unassigned tensor identifier.");
        var emitted = new bool[valueCount];
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            var node = nodes[i];
            node.Operator.Validate();
            if (node.SourceIndex < -1) throw new InvalidOperationException("Invalid graph source index.");
            if (node.IsWeightPreparation && node.Contract is { Effects: not OperatorEffects.None })
                throw new InvalidOperationException("Weight preparation cannot reorder stateful or opaque operators.");
            // ProgramStep carries ordered operands including repeated references. Native
            // adapters may expose only the distinct dependencies to this scheduler.
            if (node is ProgramStep { Semantics: { } operation } bound &&
                (!operation.Accepts(bound.Inputs.Length) || bound.Outputs.Length != 1))
                throw Invalid();
            group[i] = node.IsWeightPreparation ? n : i;
            foreach (var input in node.Inputs)
            {
                if (node.IsWeightPreparation && node is ProgramStep &&
                    (input.Producer < 0 ? input.Role is not (ValueRole.Parameter or ValueRole.Constant)
                        : input.Producer >= i || !nodes[input.Producer].IsWeightPreparation))
                    throw new InvalidOperationException("Weight preparation requires immutable inputs.");
                if ((uint)input.Id >= valueCount || !EqualityComparer<TValue>.Default.Equals(input, byId[input.Id]) ||
                    input.Producer >= i || input.Producer >= 0 && !emitted[input.Id]) throw Invalid();
            }
            foreach (var output in node.Outputs)
            {
                if ((uint)output.Id >= valueCount || !EqualityComparer<TValue>.Default.Equals(output, byId[output.Id]) ||
                    output.Producer != i || emitted[output.Id]) throw Invalid();
                emitted[output.Id] = true;
            }
        }

        // Move only immutable preparations next to their first use. A stable counting
        // sort keeps dependencies in order without one graph traversal per boundary.
        for (int i = n - 1; i >= 0; i--)
            foreach (var edge in nodes[i].Inputs)
                if (edge.Producer >= 0 && nodes[edge.Producer].IsWeightPreparation)
                    group[edge.Producer] = Math.Min(group[edge.Producer], group[i]);
        var next = new int[n + 2];
        foreach (int target in group) next[target + 1]++;
        for (int i = 1; i < next.Length; i++) next[i] += next[i - 1];
        var order = new int[n];
        for (int i = 0; i < n; i++)
        {
            int position = next[group[i]]++;
            order[position] = i;
            if (group[i] != n && !nodes[i].IsWeightPreparation) cuts[position + 1] = true;
        }
        if (n > 0 && group.AsSpan().Contains(n)) cuts[next[n - 1]] = false;
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            var node = nodes[order[i]];
            foreach (var edge in node.Outputs)
            {
                producer[edge.Id] = i;
                if (!edge.PublicOutput) last[edge.Id] = i;
            }
            foreach (var edge in node.Inputs)
            {
                if (producer[edge.Id] >= i) throw Invalid();
                last[edge.Id] = Math.Max(last[edge.Id], i);
            }
        }
        var blocked = new int[n + 2];
        for (int i = 0; i < valueCount; i++)
        {
            if (producer[i] < 0) continue;
            if (!emitted[i]) throw Invalid();
            if (byId[i].CanTransfer || last[i] == producer[i]) continue;
            blocked[producer[i] + 1]++;
            blocked[last[i] + 1]--;
        }
        int barriers = 0;
        for (int i = 1; i < n; i++)
        {
            barriers += blocked[i];
            if (barriers > 0) cuts[i] = false;
        }
        return new(order, producer, last, cuts);
    }

    private static InvalidOperationException Invalid() =>
        new("Invalid graph dependency, unavailable tensor or duplicate producer.");
}
