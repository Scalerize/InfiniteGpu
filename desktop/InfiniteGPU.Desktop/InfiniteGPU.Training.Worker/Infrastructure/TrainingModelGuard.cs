using InfiniteGPU.Training.Infrastructure.Model;
using InfiniteGPU.Contracts.Models;

namespace InfiniteGPU.Training.Infrastructure;

/// <summary>Do not let user-uploaded graphs redirect ORT to local or network files.</summary>
internal static class TrainingModelGuard
{
    internal static Graph Verify(string path, bool requireSgd = false, bool requireMeanLoss = false)
    {
        using var stream = File.OpenRead(path);
        var model = Header.Parser.WithDiscardUnknownFields(true).ParseFrom(stream);
        if (model.Graph is null || model.Graph.Node.Count == 0 ||
            model.Functions.Count != 0 || model.TrainingInfo.Count != 0 || model.Configuration.Count != 0)
            throw new InvalidDataException("A self-contained ORT training graph is required.");
        int remaining = 65536;
        VerifyGraph(model.Graph, 0, ref remaining);
        if (requireSgd && !StatelessSgd(model.Graph))
            throw new NotSupportedException("Synchronous SGD requires the stateless ORT SGD optimizer.");
        if (requireMeanLoss && !HasMeanLoss(model.Graph))
            throw new NotSupportedException("Synchronous SGD requires a deterministic scalar mean loss with one contribution per sample.");
        return model.Graph;
    }

    private static bool StatelessSgd(Graph graph) =>
        graph is { Node.Count: 1 or 2, Initializer.Count: 0, SparseInitializer.Count: 0,
            Output: [{ Type.TensorType: { } type } output] } &&
        (graph.Node.Count == 1 || type.Shape is { Dim.Count: 0 }) &&
        SgdOptimizer.IsStateless(graph.Node.Select(n =>
            new SgdOptimizer.Node(n.Domain, n.OpType, n.Input, n.Output, n.Attribute.Count)).ToArray(),
            output.Name, type.ElemType);

    internal static bool CanReuse(Graph training, Graph optimizer) =>
        StatelessSgd(optimizer) && IsDeterministic(training) &&
        training.Node.Any(n => n.OpType == "InPlaceAccumulatorV2" && n.Input.Count >= 3);

    // Validate the final partial batch before advancing the optimizer on any preceding
    // mini-batch. InputNames(true) later checks the exact set of user-supplied names,
    // excluding parameters and private accumulation buffers.
    internal static void VerifyBatches(Graph model, TrainingJob job)
    {
        if (model.Input.Any(input => FrozenWeightPorts.IsPrivate(input.Name)))
            throw new InvalidDataException("This training model can only apply a verified external gradient.");
        if (job.ShardIndex < 0) return;
        var (_, samples) = TrainingShardPlanner.ComputeRange(job.Round, job.TotalSamples, job.ShardIndex, job.ShardCount);
        int batch = job.BatchSize == 0 ? samples : Math.Min(job.BatchSize, samples);
        var types = model.Input.ToDictionary(x => x.Name, x => x.Type?.TensorType, StringComparer.Ordinal);
        var shared = TrainingInputAxes.SharedNames(job.Tensors.Select(input =>
        {
            if (!types.TryGetValue(input.Name, out var type) || type == null || type.ElemType != input.ElementType)
                throw new InvalidDataException("A training input does not match the declared name or type.");
            return (input.Name, type.Shape?.Dim.Select(d => d.HasDimValue ? null : d.DimParam).ToArray() ?? [string.Empty]);
        }));
        if (shared.Count != 0 && job.SlicesDataset && !HasMeanLoss(model))
            throw new NotSupportedException("Shared training inputs require an independent mean loss for row splits.");
        Validate(batch);
        if (samples % batch != 0) Validate(samples % batch);

        void Validate(int rows)
        {
            var symbols = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var input in job.Tensors)
            {
                var type = types[input.Name]!;
                if (shared.Contains(input.Name) != input.Shared || input.Dimensions is not { Length: <= 32 } ||
                    !input.Shared && (input.Dimensions.Length == 0 || input.Dimensions[0] != samples))
                    throw new InvalidDataException("A training input does not match the declared name, type or shard.");
                if (type.Shape == null) continue;
                var dims = type.Shape.Dim;
                if (dims.Count != input.Dimensions.Length)
                    throw new InvalidDataException("A training input has an incompatible rank.");
                for (int axis = 0; axis < dims.Count; ++axis)
                {
                    long size = axis == 0 && !input.Shared ? rows : input.Dimensions[axis];
                    var dim = dims[axis];
                    if (size < 1 || dim.HasDimValue && size != dim.DimValue ||
                        dim.HasDimParam && dim.DimParam.Length > 0 &&
                        !symbols.TryAdd(dim.DimParam, size) && symbols[dim.DimParam] != size)
                        throw new InvalidDataException("A training batch violates the graph's shape constraints.");
                }
            }
        }
    }

    private static bool IsDeterministic(Graph graph) => !graph.Node.Any(static n =>
        n.OpType is "BatchNormalization" or "Dropout" or "Multinomial" or "Bernoulli" ||
        n.OpType.StartsWith("Random", StringComparison.Ordinal) ||
        n.Attribute.Any(static a => a.Graph is not null || a.Graphs.Count != 0));

    // Sample independence is also a model contract. Reject graph patterns known to invalidate the equivalence.
    internal static bool HasMeanLoss(Graph graph)
    {
        if (graph.Output.Count == 0 || !IsDeterministic(graph)) return false;
        var producer = graph.Node.SingleOrDefault(n => n.Output.FirstOrDefault() == graph.Output[0].Name);
        return producer != null && TrainingMeanLoss.Accepts(producer.Domain, producer.OpType,
            producer.Input.Count, producer.Attribute.Select(a => (a.Name, a.IntValue, a.StringValue.Memory)));
    }

    private static void VerifyGraph(Graph graph, int depth, ref int remaining)
    {
        if (depth > 8 || graph.Node.Count > remaining || graph.Initializer.Count > 65536 ||
            graph.SparseInitializer.Count > 65536 || graph.Input.Count > FrozenWeightPorts.MaxInputs || graph.Output.Count > 4096)
            throw new NotSupportedException("The training graph exceeds local operator or metadata limits.");
        var inputs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var port in graph.Input)
            if (string.IsNullOrWhiteSpace(port.Name) || InvalidName(port.Name) || !inputs.Add(port.Name))
                throw new InvalidDataException("A graph input name must be unique and nonempty.");
        remaining -= graph.Node.Count;
        foreach (var initializer in graph.Initializer)
            VerifyTensor(initializer);
        foreach (var initializer in graph.SparseInitializer)
            VerifySparse(initializer);
        foreach (var node in graph.Node)
        {
            if (node.Domain is not ("" or "ai.onnx" or "com.microsoft" or "ai.onnx.preview.training") ||
                node.OpType is "Loop" or "Scan" or "ATen" or "PythonOp" or "PythonOpGrad" or "Send" or "Recv" ||
                node.OpType.Length is < 1 or > 128 || node.OpType.Any(static c => !char.IsAsciiLetterOrDigit(c) && c != '_'))
                throw new InvalidDataException("Custom operators are not supported.");
            if (node.Input.Count > 4096 || node.Output.Count > 4096 || node.Attribute.Count > 256 ||
                node.Input.Any(InvalidName) || node.Output.Any(InvalidName))
                throw new InvalidDataException("Invalid training operator declarations.");
            HashSet<string>? names = null;
            foreach (var attribute in node.Attribute)
            {
                if (attribute.Name.Length == 0 || InvalidName(attribute.Name) ||
                    !(names ??= new(StringComparer.Ordinal)).Add(attribute.Name))
                    throw new InvalidDataException("Invalid training operator attribute.");
                if (attribute.Tensor is { } tensor) VerifyTensor(tensor);
                foreach (var item in attribute.Tensors) VerifyTensor(item);
                if (attribute.SparseTensor is { } sparse) VerifySparse(sparse);
                foreach (var item in attribute.SparseTensors) VerifySparse(item);
                if (attribute.Graph is { } nested) VerifyGraph(nested, depth + 1, ref remaining);
                foreach (var item in attribute.Graphs) VerifyGraph(item, depth + 1, ref remaining);
            }
        }
    }

    private static void VerifySparse(SparseTensor sparse)
    {
        if (sparse.Values is null || sparse.Indices is not { DataType: 7 })
            throw new InvalidDataException("Sparse training tensors need values and INT64 indices.");
        VerifyDimensions(sparse.Dims);
        VerifyTensor(sparse.Values);
        VerifyTensor(sparse.Indices);
    }

    private static bool InvalidName(string name) => name.Length > 4096 || name.Contains('\0');

    private static void VerifyDimensions(IReadOnlyList<long> dimensions)
    {
        if (dimensions.Count > 256) throw new InvalidDataException("Invalid training tensor rank.");
        long elements = 1;
        // Check every dimension, including the other axes of an empty tensor.
        foreach (long axis in dimensions)
        {
            if (axis < 0 || axis > Array.MaxLength / elements)
                throw new InvalidDataException("The training tensor exceeds local shape limits.");
            elements *= Math.Max(axis, 1);
        }
    }

    private static void VerifyTensor(Tensor tensor)
    {
        if (tensor.DataLocation != 0 || tensor.ExternalData.Count > 0 || tensor.Segment is not null)
            throw new InvalidDataException("External or segmented tensor data is forbidden in a training job.");
        if (tensor.DataType is < 1 or 8 or 14 or 15 or > 16)
            throw new NotSupportedException("Numeric fixed-width training tensors are required.");
        VerifyDimensions(tensor.Dims);
    }
}
