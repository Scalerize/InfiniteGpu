using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed class TensorEdge : IProgramValue
{
    internal const int GraphInput = -1;
    internal const int Weight = -2;

    public required int Id { get; init; }
    public required string Name { get; init; }
    public required int Producer { get; set; }
    public int LastUse { get; set; }
    public required TensorLayout Layout { get; init; }
    public required long Bytes { get; init; }
    public TensorProto? Dense { get; init; }
    public SparseTensorProto? Sparse { get; init; }
    public required long SerializedBytes { get; init; }
    public long RemoteRuns { get; init; }
    public ValueInfoProto? Annotation { get; init; }
    public bool PublicOutput { get; set; }
    internal bool CheckResultExtent { get; set; }
    public ValueInfoProto Declaration => Annotation ?? Layout.AsBoundary(Name);
    public bool CanTransfer => Layout.CanTransfer;
    public ValueRole Role => Producer switch
    {
        GraphInput => ValueRole.Input,
        Weight => ValueRole.Parameter,
        _ => PublicOutput ? ValueRole.Output : ValueRole.Intermediate
    };
    ValueShape IProgramValue.Shape => new((ScalarType)Layout.ElementType, Layout.HasVariableSize
        ? Layout.Dimensions.Select((d, i) => Layout.IsVariable(i) ? new Axis($"extent_{Id}_{i}") : new Axis(d)).ToArray()
        : Array.ConvertAll(Layout.Dimensions, static d => new Axis(d)));
}

internal sealed record Operation(
    int SourceIndex, TensorEdge[] Inputs, TensorEdge[] Outputs,
    long WireBytes, long ExtraMemory, double Work, bool IsWeightPreparation,
    OperatorKey Operator) : IProgramStep<TensorEdge>
{
    public PortableOperation? Semantics { get; init; }
}

/// <summary>One shape, liveness and dependency analysis per submission. Does not mutate the source protobuf.</summary>
internal sealed class OnnxGraph
{
    private readonly Dictionary<string, ValueInfoProto> _annotations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TensorEdge> _values = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _versions = new(StringComparer.Ordinal);
    internal IOperatorSchemas Schemas { get; }
    internal OperatorShapes Shapes { get; }
    internal IReadOnlySet<string>? MutableOutputs { get; }
    internal long Iterations { get; }
    internal OperatorKey Key(NodeProto node) =>
        OperatorKey.Onnx(node.Domain, node.OpType, _versions.GetValueOrDefault(node.Domain, 1));
    internal OperatorSchema Schema(NodeProto node) => Schemas.Resolve(Key(node));
    private int _layoutElements;

    public ModelProto Model { get; }
    public ModelProto OriginalModel { get; }
    public OnnxWeights Weights { get; }
    public Operation[] Nodes { get; }
    public bool[] CanCut { get; }
    public TensorEdge[] Results { get; }
    public long HeaderBytes { get; }
    public long GraphHeaderBytes { get; }
    public double TotalWork { get; private set; }
    public double ActivationVolume { get; private set; }
    internal bool HasVariableSize { get; private set; }
    public IEnumerable<TensorEdge> Values => _values.Values;
    public int ValueCount => _values.Count;
    public TensorEdge this[string name] => _values[name];
    internal bool TryResolve(string name, out TensorEdge value) => _values.TryGetValue(name, out value!);

    public OnnxGraph(ModelProto model, IReadOnlyDictionary<string, TensorLayout> inputs,
        OnnxWeights weights, CancellationToken token, int depth = 0, ModelProto? originalModel = null,
        IOperatorSchemas? schemas = null, long iterations = 1, OperatorShapes? shapes = null,
        IReadOnlySet<string>? mutableOutputs = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        token.ThrowIfCancellationRequested();
        var graph = model.Graph ?? throw new InvalidOperationException("Missing ONNX graph.");
        if (graph.Output.Count == 0) throw new InvalidOperationException("A model must expose a result.");
        if (model.IrVersion < 4 || model.TrainingInfo.Count != 0 || model.Functions.Count != 0)
            throw new NotSupportedException("Export an inference model with IR >= 4 and inline local functions before partitioning.");

        OriginalModel = originalModel ?? model;
        if (depth == 0 && originalModel == null)
        {
            model = PortableKernels.Lower(model, token);
            graph = model.Graph;
        }
        Model = model;
        Iterations = iterations;
        Schemas = schemas ?? OperatorSchemas.Standard;
        Shapes = shapes ?? OperatorShapes.Standard;
        MutableOutputs = mutableOutputs;
        foreach (var import in model.OpsetImport)
            if (!_versions.TryAdd(import.Domain, import.Version)) throw InvalidGraph();
        Weights = weights;
        HeaderBytes = CreateHeader().CalculateSize();
        GraphHeaderBytes = CreateGraph(0).CalculateSize();
        _values.EnsureCapacity(graph.Input.Count + graph.Initializer.Count + graph.Node.Count);
        foreach (var value in graph.ValueInfo) _annotations[value.Name] = value;
        foreach (var output in graph.Output)
            if (depth == 0 || output.Type != null) _annotations[output.Name] = output;

        // Bind by declared symbolic name across all feeds, including zero-length KV caches and scalar inputs.
        var feeds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in graph.Input)
        {
            if (!feeds.Add(input.Name)) throw InvalidGraph();
            if (inputs.TryGetValue(input.Name, out var actual) && (depth == 0 || input.Type != null))
                TensorLayout.Bind(input, actual, _symbols);
        }
        foreach (var pair in inputs)
            if (!feeds.Contains(pair.Key)) throw new ArgumentException("Feed is not an input of this model.", nameof(inputs));
        OnnxConstraints.CheckDimensions(model, _symbols);

        foreach (var tensor in graph.Initializer)
        {
            token.ThrowIfCancellationRequested();
            var (layout, wireBytes, remoteRuns) = weights.Inspect(tensor);
            Add(new()
            {
                Id = _values.Count, Name = tensor.Name, Producer = TensorEdge.Weight,
                Layout = layout, Dense = tensor, Bytes = layout.ByteCount, SerializedBytes = wireBytes, RemoteRuns = remoteRuns
            });
        }
        foreach (var sparse in graph.SparseInitializer)
        {
            var (layout, bytes) = SparseTensorData.Measure(sparse);
            Add(new()
            {
                Id = _values.Count, Name = sparse.Values.Name, Producer = TensorEdge.Weight,
                Layout = layout, Sparse = sparse,
                Bytes = bytes,
                SerializedBytes = OnnxWeights.WireBytes(sparse.CalculateSize())
            });
        }
        foreach (var input in graph.Input)
        {
            if (_values.ContainsKey(input.Name))
            {
                if (inputs.ContainsKey(input.Name)) throw new NotSupportedException("Overriding embedded weights is not supported.");
                continue;
            }
            var layout = inputs.TryGetValue(input.Name, out var actual)
                ? actual with { ElementType = input.Type?.TensorType?.ElemType ?? actual.ElementType }
                : TensorLayout.Resolve(input, _symbols) ?? throw new ArgumentException("Provide sample shapes for all dynamic inputs.");
            if (depth == 0 && LowPrecision.IsInternal(layout.ElementType) && !layout.CanTransfer)
                throw new NotSupportedException("Packed and FP8 tensors must remain internal to a stage. Expose a dense graph input.");
            AddEdge(input.Name, layout, TensorEdge.GraphInput, input);
        }

        int pendingResults = 0;
        Nodes = new Operation[graph.Node.Count];
        for (int i = 0; i < Nodes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var node = graph.Node[i];
            ExecutionAdmission.CheckOperator(node);
            var key = Key(node);
            LibrarySchemas.Standard.Onnx(key)?.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
            var inputsByPosition = new TensorLayout?[node.Input.Count];
            var edges = new List<TensorEdge>(node.Input.Count);
            bool staticInputs = true;
            bool variable = false;
            HashSet<int>? seen = node.Input.Count > 8 ? new() : null;
            for (int j = 0; j < node.Input.Count; j++)
            {
                if (node.Input[j].Length == 0) continue; // omitted optional parameter
                if (!_values.TryGetValue(node.Input[j], out var edge)) throw InvalidGraph();
                inputsByPosition[j] = edge.Layout;
                variable |= edge.Layout.HasVariableSize;
                if (seen?.Add(edge.Id) ?? !edges.Contains(edge)) edges.Add(edge);
                if (edge.Producer == TensorEdge.GraphInput || (edge.Producer >= 0 && !Nodes[edge.Producer].IsWeightPreparation))
                    staticInputs = false;
            }
            if (ImageDecoderPlan.Matches(node) && (depth != 0 || key.Version < ImageDecoderPlan.MinimumOpset ||
                edges is not [{ Producer: TensorEdge.GraphInput }]))
                throw ImageDecoderPlan.Unsupported();
            TensorLayout[]? branchLayouts = null;
            double nestedWork = 0;
            long innerBytes;
            if (node.OpType == "If")
                (branchLayouts, innerBytes) = ConditionalBranches.Analyze(this, node, edges, depth, token);
            else if (node.OpType is "Loop" or "Scan")
                (branchLayouts, innerBytes, nestedWork) = BoundedIteration.Analyze(this, node,
                    inputsByPosition, edges, depth, token);
            else innerBytes = InspectAttributes(node);
            if (pendingResults != 0 && edges.Any(static edge => edge.CheckResultExtent))
                throw new ArgumentException("A data-dependent intermediate must have a dynamic declaration.");
            var call = new ShapeCall(key, node, inputsByPosition);
            var binding = Shapes.Bind(key);
            var lower = variable && branchLayouts == null && !binding.VariableCardinality
                ? ShapeInference.LowerEndpoint(call) : null;
            var results = new List<TensorEdge>(node.Output.Count);
            long outputVolume = 0;
            for (int j = 0; j < node.Output.Count; j++)
            {
                string name = node.Output[j];
                if (name.Length == 0) continue;
                _annotations.TryGetValue(name, out var annotation);
                var declared = TensorLayout.Resolve(annotation, _symbols);
                var layout = branchLayouts?[j] ?? (lower is { } minimum
                    ? ShapeInference.Interval(binding, call, minimum, j)
                    : binding.Output(call, j, declared));
                bool checkExtent = false;
                if (annotation != null)
                {
                    if (annotation.Type?.TensorType == null) throw new NotSupportedException("Only dense tensor activations can be distributed.");
                    checkExtent = TensorLayout.Bind(annotation, layout, _symbols,
                        allowResultCheck: depth == 0 && binding.VariableCardinality);
                }
                var result = AddEdge(name, layout, i, annotation);
                result.CheckResultExtent = checkExtent;
                if (checkExtent) ++pendingResults;
                outputVolume = checked(outputVolume + result.Bytes);
                results.Add(result);
            }
            if (binding.Estimate != null && node.Output.Count > 0 && node.Output[0].Length != 0)
                call = call with { PrimaryOutput = results[0].Layout };
            var cost = binding.Estimate?.Invoke(call) ?? default;
            if (cost.WorkspaceBytes < 0 || !double.IsFinite(cost.Work) || cost.Work < 0) throw InvalidGraph();
            innerBytes = checked(innerBytes + cost.WorkspaceBytes);
            // A folded conversion can leave a dense copy of the packed weight resident
            // in the native session across all later operations, even after its last use.
            if (staticInputs && key is { Domain: "", Name: "Cast" or "CastLike" or "DequantizeLinear" } &&
                call.Has(0) && LowPrecision.IsInternal(call.Input(0).ElementType) &&
                call.PrimaryOutput is { CanTransfer: true })
                innerBytes = checked(innerBytes + outputVolume);
            // A seed can be a constant at initialization yet carry a new value at every later interval.
            bool preparation = staticInputs && Schemas.Resolve(key) is { CanPrepare: true, Effects: OperatorEffects.None } &&
                (MutableOutputs == null || !node.Output.Any(MutableOutputs.Contains));
            double work = Math.Max(cost.Work, EstimateWork(node, inputsByPosition, outputVolume)) + nestedWork;
            Nodes[i] = new Operation(i, edges.ToArray(), results.ToArray(), OnnxWeights.WireBytes(node.CalculateSize()),
                innerBytes, work, preparation, key)
            {
                Semantics = Formats.Onnx.OnnxOperations.Normalize(node, key.Version,
                    inputsByPosition.Length == 0 ? -1 : inputsByPosition[0]?.Dimensions.Length ?? -1)
            };
            TotalWork += work;
            ActivationVolume += outputVolume;
        }

        Results = new TensorEdge[graph.Output.Count];
        for (int i = 0; i < Results.Length; i++)
        {
            if (!_values.TryGetValue(graph.Output[i].Name, out var item) || item.PublicOutput) throw InvalidGraph();
            if (depth == 0 || graph.Output[i].Type != null)
                TensorLayout.Bind(graph.Output[i], item.Layout, _symbols, item.CheckResultExtent);
            if (item.CheckResultExtent) --pendingResults;
            if (depth == 0 && !item.Layout.CanTransfer)
                throw new NotSupportedException("The terminal output cannot be represented by the binary tensor contract.");
            item.PublicOutput = true;
            Results[i] = item;
        }
        if (pendingResults != 0) throw new ArgumentException("A variable declaration is required for internal values.");
        PackedPreparations.Attach(Nodes, MutableOutputs, token);
        CanCut = OrderByDependency(token);
    }

    private TensorEdge AddEdge(string name, TensorLayout layout, int producer, ValueInfoProto? declared)
    {
        // A missing shape means unknown rank, not a scalar. Compiled boundaries require rank information.
        var annotation = declared?.Type?.TensorType?.Shape == null ? layout.AsBoundary(name) : declared;
        var edge = new TensorEdge
        {
            Id = _values.Count, Name = name, Producer = producer, Layout = layout, Bytes = layout.ByteCount,
            Annotation = annotation, SerializedBytes = OnnxWeights.WireBytes(annotation.CalculateSize())
        };
        Add(edge);
        return edge;
    }

    private void Add(TensorEdge edge)
    {
        // A short sequence of operators can repeatedly propagate a large shape or a
        // shape expression even when the serialized annotations themselves are tiny.
        HasVariableSize |= edge.Layout.HasVariableSize;
        _layoutElements = checked(_layoutElements + edge.Layout.Dimensions.Length +
            (edge.Layout.Minimum?.Length ?? 0) + (edge.Layout.Integers?.Length ?? 0) + (edge.Layout.Reals?.Length ?? 0));
        if (_layoutElements > 1048576 || _values.Count >= 262144)
            throw new NotSupportedException("Too many intermediate ONNX values or inferred dimensions.");
        if (string.IsNullOrWhiteSpace(edge.Name) || !_values.TryAdd(edge.Name, edge)) throw InvalidGraph();
    }

    public ModelProto CreateHeader() => CreateHeader(Model);

    internal static ModelProto CreateHeader(ModelProto model)
    {
        var header = new ModelProto
        {
            IrVersion = model.IrVersion, ProducerName = model.ProducerName, ProducerVersion = model.ProducerVersion,
            Domain = model.Domain, ModelVersion = model.ModelVersion, DocString = model.DocString
        };
        header.OpsetImport.Add(model.OpsetImport);
        header.MetadataProps.Add(model.MetadataProps);
        return header;
    }

    public GraphProto CreateGraph(int id) => new() { Name = $"InfiniteGPU.stage-{id:D3}" };

    private bool[] OrderByDependency(CancellationToken token)
    {
        var schedule = ProgramSchedule.Analyze(Nodes, Values, ValueCount, token);
        var ordered = new Operation[Nodes.Length];
        for (int i = 0; i < ordered.Length; i++) ordered[i] = Nodes[schedule.Order[i]];
        Array.Copy(ordered, Nodes, ordered.Length);
        foreach (var value in Values)
        {
            value.Producer = schedule.Producer[value.Id];
            value.LastUse = schedule.LastUse[value.Id];
        }
        return schedule.CanCut;
    }

    private static double EstimateWork(NodeProto node, TensorLayout?[] inputs, long outputBytes)
    {
        // A conversion performs one operation per element. Its wider result
        // already contributes its full byte cost to liveness and transfers.
        // Using bytes as operations too would reward exporting a promoted
        // intermediate to balance a cheap cast against a real computation.
        double operations = node.OpType is "Cast" or "CastLike" && inputs is [{ } value, ..]
            ? Math.Max(1L, TensorLayout.Elements(value.Dimensions)) : Math.Max(1L, outputBytes);
        if (node.OpType is "MatMul" or "Gemm" or "MatMulInteger" && inputs.Length > 0 &&
            inputs[0] is { Dimensions.Length: > 0 } a)
            operations *= Math.Max(1L, a.Dimensions[^1]);
        if (node.OpType == "Conv" && inputs.Length > 1 && inputs[1] is { Dimensions.Length: > 1 } weights)
            for (int i = 1; i < weights.Dimensions.Length; i++) operations *= Math.Max(1L, weights.Dimensions[i]);
        if (!double.IsFinite(operations)) throw InvalidGraph();
        return operations;
    }

    private static long InspectAttributes(NodeProto node)
    {
        long bytes = 0;
        foreach (var attribute in node.Attribute)
        {
            if (attribute.G != null || attribute.Graphs.Count != 0)
                throw new NotSupportedException("Only bounded If branches can be compiled as control flow.");
            if (attribute.T != null) bytes = checked(bytes + OnnxWeights.Inline(attribute.T).ByteCount);
            foreach (var item in attribute.Tensors) bytes = checked(bytes + OnnxWeights.Inline(item).ByteCount);
            if (attribute.SparseTensor != null || attribute.SparseTensors.Count != 0)
                throw new NotSupportedException("Sparse attributes are unsupported.");
        }
        return bytes;
    }

    private static InvalidOperationException InvalidGraph() =>
        new("The ONNX graph is not topologically sorted, has duplicate values, or refers to an undefined value.");
}
