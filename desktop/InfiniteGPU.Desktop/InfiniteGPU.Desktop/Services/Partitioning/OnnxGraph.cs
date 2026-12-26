using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal sealed class TensorEdge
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
    public ValueInfoProto Declaration => Annotation ?? Layout.AsBoundary(Name);
}

internal sealed record Operation(
    int SourceIndex, TensorEdge[] Inputs, TensorEdge[] Outputs,
    long WireBytes, long ExtraMemory, double Work, bool IsWeightPreparation);

/// <summary>One shape, liveness and dependency analysis per submission. Does not mutate the source protobuf.</summary>
internal sealed class OnnxGraph
{
    private readonly Dictionary<string, ValueInfoProto> _annotations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _symbols = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TensorEdge> _values = new(StringComparer.Ordinal);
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
    public IEnumerable<TensorEdge> Values => _values.Values;
    public int ValueCount => _values.Count;
    public TensorEdge this[string name] => _values[name];
    internal bool TryResolve(string name, out TensorEdge value) => _values.TryGetValue(name, out value!);

    public OnnxGraph(ModelProto model, IReadOnlyDictionary<string, TensorLayout> inputs,
        OnnxWeights weights, CancellationToken token, int depth = 0, ModelProto? originalModel = null)
    {
        ArgumentNullException.ThrowIfNull(model);
        token.ThrowIfCancellationRequested();
        var graph = model.Graph ?? throw new InvalidOperationException("Missing ONNX graph.");
        if (graph.Output.Count == 0) throw new InvalidOperationException("A model must expose a result.");
        if (model.IrVersion < 4 || model.TrainingInfo.Count != 0 || model.Functions.Count != 0)
            throw new NotSupportedException("Export an inference model with IR >= 4 and inline local functions before partitioning.");

        Model = model;
        OriginalModel = originalModel ?? model;
        Weights = weights;
        HeaderBytes = CreateHeader().CalculateSize();
        GraphHeaderBytes = CreateGraph(0).CalculateSize();
        _values.EnsureCapacity(graph.Input.Count + graph.Initializer.Count + graph.Node.Count);
        foreach (var value in graph.ValueInfo) _annotations[value.Name] = value;
        foreach (var output in graph.Output) _annotations[output.Name] = output;

        // Bind by declared symbolic name across all feeds, including zero-length KV caches and scalar inputs.
        var feeds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var input in graph.Input)
        {
            if (!feeds.Add(input.Name)) throw InvalidGraph();
            if (inputs.TryGetValue(input.Name, out var actual)) TensorLayout.Bind(input, actual, _symbols);
        }
        foreach (var pair in inputs)
            if (!feeds.Contains(pair.Key)) throw new ArgumentException("Feed is not an input of this model.", nameof(inputs));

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
            var values = OnnxWeights.Inline(sparse.Values ?? throw InvalidGraph());
            var indices = OnnxWeights.Inline(sparse.Indices ?? throw InvalidGraph());
            var layout = new TensorLayout(values.ElementType, sparse.Dims.ToArray());
            Add(new()
            {
                Id = _values.Count, Name = sparse.Values.Name, Producer = TensorEdge.Weight,
                Layout = layout, Sparse = sparse,
                Bytes = checked(layout.ByteCount + values.ByteCount + indices.ByteCount),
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
                ? actual with { ElementType = input.Type.TensorType.ElemType }
                : TensorLayout.Resolve(input, _symbols) ?? throw new ArgumentException("Provide sample shapes for all dynamic inputs.");
            AddEdge(input.Name, layout, TensorEdge.GraphInput, input);
        }

        Nodes = new Operation[graph.Node.Count];
        for (int i = 0; i < Nodes.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var node = graph.Node[i];
            ExecutionAdmission.CheckOperator(node);
            var inputsByPosition = new TensorLayout?[node.Input.Count];
            var edges = new List<TensorEdge>(node.Input.Count);
            bool staticInputs = true;
            HashSet<int>? seen = node.Input.Count > 8 ? new() : null;
            for (int j = 0; j < node.Input.Count; j++)
            {
                if (node.Input[j].Length == 0) continue; // omitted optional parameter
                if (!_values.TryGetValue(node.Input[j], out var edge)) throw InvalidGraph();
                inputsByPosition[j] = edge.Layout;
                if (seen?.Add(edge.Id) ?? !edges.Contains(edge)) edges.Add(edge);
                if (edge.Producer == TensorEdge.GraphInput || (edge.Producer >= 0 && !Nodes[edge.Producer].IsWeightPreparation))
                    staticInputs = false;
            }
            TensorLayout[]? branchLayouts = null;
            long innerBytes;
            if (node.OpType == "If")
                (branchLayouts, innerBytes) = ConditionalBranches.Analyze(this, node, edges, depth, token);
            else innerBytes = InspectAttributes(node);
            var results = new List<TensorEdge>(node.Output.Count);
            long outputVolume = 0;
            for (int j = 0; j < node.Output.Count; j++)
            {
                string name = node.Output[j];
                if (name.Length == 0) continue;
                _annotations.TryGetValue(name, out var annotation);
                var declared = TensorLayout.Resolve(annotation, _symbols);
                var layout = branchLayouts?[j] ?? ShapeInference.Output(node, inputsByPosition, j, declared);
                if (annotation != null)
                {
                    if (annotation.Type?.TensorType == null) throw new NotSupportedException("Only dense tensor activations can be distributed.");
                    TensorLayout.Bind(annotation, layout, _symbols);
                }
                var result = AddEdge(name, layout, i, annotation);
                outputVolume = checked(outputVolume + result.Bytes);
                results.Add(result);
            }
            bool preparation = staticInputs && node.Domain is "" or "ai.onnx"
                && node.OpType is "Identity" or "Constant" or "Transpose" or "Cast";
            double work = EstimateWork(node, inputsByPosition, outputVolume);
            Nodes[i] = new Operation(i, edges.ToArray(), results.ToArray(), OnnxWeights.WireBytes(node.CalculateSize()),
                innerBytes, work, preparation);
            TotalWork += work;
            ActivationVolume += outputVolume;
        }

        Results = new TensorEdge[graph.Output.Count];
        for (int i = 0; i < Results.Length; i++)
        {
            if (!_values.TryGetValue(graph.Output[i].Name, out var item) || item.PublicOutput) throw InvalidGraph();
            TensorLayout.Bind(graph.Output[i], item.Layout, _symbols);
            if (depth == 0 && !item.Layout.CanTransfer)
                throw new NotSupportedException("The terminal output cannot be represented by the binary tensor contract.");
            item.PublicOutput = true;
            Results[i] = item;
        }
        CanCut = OrderByDependency();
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
        _layoutElements = checked(_layoutElements + edge.Layout.Dimensions.Length +
            (edge.Layout.Integers?.Length ?? 0) + (edge.Layout.Reals?.Length ?? 0));
        if (_layoutElements > 1048576 || _values.Count >= 262144)
            throw new NotSupportedException("Too many intermediate ONNX values or inferred dimensions.");
        if (string.IsNullOrWhiteSpace(edge.Name) || !_values.TryAdd(edge.Name, edge)) throw InvalidGraph();
    }

    public ModelProto CreateHeader()
    {
        var header = new ModelProto
        {
            IrVersion = Model.IrVersion, ProducerName = Model.ProducerName, ProducerVersion = Model.ProducerVersion,
            Domain = Model.Domain, ModelVersion = Model.ModelVersion, DocString = Model.DocString
        };
        header.OpsetImport.Add(Model.OpsetImport);
        header.MetadataProps.Add(Model.MetadataProps);
        return header;
    }

    public GraphProto CreateGraph(int id) => new() { Name = $"InfiniteGPU.stage-{id:D3}" };

    private bool[] OrderByDependency()
    {
        // Some exporters place a transpose of the token embedding at the beginning for the
        // final language head. Move such immutable preparations next to their first use.
        int n = Nodes.Length;
        var canCut = new bool[n + 1];
        canCut[0] = canCut[n] = true;
        var group = new int[n];
        for (int i = 0; i < n; i++) group[i] = Nodes[i].IsWeightPreparation ? n : i;
        for (int i = n - 1; i >= 0; --i)
            foreach (var input in Nodes[i].Inputs)
                if (input.Producer >= 0 && Nodes[input.Producer].IsWeightPreparation)
                    group[input.Producer] = Math.Min(group[input.Producer], group[i]);

        // Stable counting sort preserves producer order within a group.
        var next = new int[n + 2];
        foreach (int target in group) next[target + 1]++;
        for (int i = 1; i < next.Length; i++) next[i] += next[i - 1];
        var ordered = new Operation[n];
        for (int i = 0; i < n; i++)
        {
            int position = next[group[i]]++;
            ordered[position] = Nodes[i];
            if (group[i] != n && !Nodes[i].IsWeightPreparation && position + 1 < next[n + 1])
                canCut[position + 1] = true;
        }
        if (n > 0 && group.Contains(n)) canCut[next[n - 1]] = false;
        Array.Copy(ordered, Nodes, n);

        for (int i = 0; i < n; i++)
        {
            foreach (var edge in Nodes[i].Outputs)
            {
                edge.Producer = i;
                edge.LastUse = edge.PublicOutput ? n : i;
            }
            foreach (var input in Nodes[i].Inputs)
            {
                if (input.Producer >= i) throw InvalidGraph();
                input.LastUse = Math.Max(input.LastUse, i);
            }
        }

        var blocked = new int[n + 2];
        foreach (var edge in _values.Values)
        {
            if (edge.Producer < 0 || edge.Layout.CanTransfer || edge.LastUse == edge.Producer) continue;
            blocked[edge.Producer + 1]++;
            blocked[edge.LastUse + 1]--;
        }
        int barriers = 0;
        for (int j = 1; j < n; j++)
        {
            barriers += blocked[j];
            if (barriers > 0) canCut[j] = false;
        }
        return canCut;
    }

    private static double EstimateWork(NodeProto node, TensorLayout?[] inputs, long outputBytes)
    {
        double operations = Math.Max(1L, outputBytes);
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
