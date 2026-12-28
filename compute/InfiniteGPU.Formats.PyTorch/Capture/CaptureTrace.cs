namespace InfiniteGPU.Compute.Operators;

/// <summary>A tied parameter occurs once with all its aliases. Buffers need not be persistent or trainable.</summary>
public sealed record ModuleTensor(string Name, string Dtype, Axis[] Shape, bool RequiresGrad, string[] Aliases,
    bool Persistent = true);

public sealed record SourceNode(string Id, string Op, string[] Inputs);
public sealed record SupervisedHead(string Selection, string[] Parameters, int Width);
public sealed record LossObjective(string? Kind, string? Output, string? Target, string? Loss = null);
public sealed record PipelineTrace(string ClassName, string Scheduler, string[] Components,
    IReadOnlyDictionary<string, long[]> Tokens, System.Text.Json.JsonElement Profile);

public sealed record ProcessorEvidence(string ClassName, string Sha256);

public sealed record CaptureTrace(string Method, SourceNode[]? Nodes)
{
    public SupervisedHead? Head { get; init; }
    public LossObjective? Objective { get; init; }
    public PipelineTrace? Pipeline { get; init; }
    public ProcessorEvidence? Processor { get; init; }
    public GenerationEvidence? Generation { get; init; }
    public WeightConversion[]? WeightConversions { get; init; }
    public ExportGuards? Guards { get; init; }
    public ExportDecomposition? Decomposition { get; init; }
    public UnreadState? OmittedState { get; init; }
    public TimeSeriesEvidence? TimeSeries { get; init; }

    internal void Validate()
    {
        if (Nodes == null) return; // ONNX differentiation starts with a graph, not an FX trace.
        if (Nodes.Length is < 1 or > 131072 || Nodes[^1]?.Op != "output")
            throw new InvalidDataException("A capture must end in a result.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        int remaining = 1 << 20;
        foreach (var node in Nodes)
        {
            if (node == null || string.IsNullOrWhiteSpace(node.Id) || string.IsNullOrWhiteSpace(node.Op) ||
                node.Id.Length > 4096 || node.Op.Length > 4096 || node.Inputs == null ||
                (remaining -= node.Inputs.Length) < 0 || !node.Inputs.All(ids.Contains) || !ids.Add(node.Id))
                throw new InvalidDataException("Invalid dependency in the source trace.");
        }
    }

    /// <summary>A schema describes effects, never permission to execute a source operation.</summary>
    public IEnumerable<(SourceNode Node, LibrarySchema? Schema)> Resolve(string torch, ILibrarySchemas schemas)
    {
        if (ReferenceEquals(schemas, LibrarySchemas.Standard))
        {
            foreach (var (node, contract) in ResolveOperations(torch, OperationCatalog.Standard))
                yield return (node, contract?.Schema);
            yield break;
        }
        if (Nodes == null) yield break;
        foreach (var node in Nodes)
            if (node.Op is not ("placeholder" or "output"))
                yield return (node, schemas.Aten(torch, node.Op));
    }

    public IEnumerable<(SourceNode Node, OperationContract? Contract)> ResolveOperations(string torch, OperationCatalog catalog)
    {
        if (Nodes == null) yield break;
        foreach (var node in Nodes)
            if (node.Op is not ("placeholder" or "output"))
                yield return (node, catalog.Aten(torch, node.Op));
    }
}

public sealed partial record CaptureManifest
{
    public ModuleTensor[] Parameters { get; init; } = [];
    public ModuleTensor[] Buffers { get; init; } = [];
    public Dictionary<string, string>? Versions { get; init; }
    public CaptureTrace? Capture { get; init; }
    public long? Seed { get; init; }

    private void CheckState()
    {
        if (Parameters == null || Buffers == null || Parameters.Length + Buffers.Length > 131072)
            throw new InvalidDataException("Invalid source state.");
        var index = new Dictionary<string, ModuleTensor>(StringComparer.Ordinal);
        foreach (var state in Parameters.Concat(Buffers))
        {
            if (state == null || state.Shape is not { Length: <= 256 } || state.Aliases == null ||
                state.Shape.Any(axis => axis.Size == null))
                throw new InvalidDataException("Invalid source tensor shape.");
            _ = ValueShape.Parse(state.Dtype);
            foreach (var name in state.Aliases.Prepend(state.Name))
                if (string.IsNullOrWhiteSpace(name) || name.Length > 4096 || index.Count >= 262144 ||
                    !index.TryAdd(name, state))
                    throw new InvalidDataException("Invalid or ambiguous parameter alias.");
        }
        CheckWeights(index);
        if (Mode != "gradients" || Parameters.Length == 0) return;
        var seen = new HashSet<ModuleTensor>(ReferenceEqualityComparer.Instance);
        foreach (var parameter in Inputs.Where(x => x.Role == "parameter"))
            if (!index.TryGetValue(parameter.Parameter!, out var state) || !state.RequiresGrad ||
                state.Dtype != parameter.Dtype || !state.Shape.AsSpan().SequenceEqual(parameter.Shape) || !seen.Add(state))
                throw new InvalidDataException("A trainable parameter has no unique source state.");
    }
}
