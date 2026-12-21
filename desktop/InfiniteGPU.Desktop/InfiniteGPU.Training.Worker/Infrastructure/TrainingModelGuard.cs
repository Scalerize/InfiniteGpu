using InfiniteGPU.Training.Infrastructure.Model;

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
        if (requireMeanLoss)
            VerifyMeanLoss(model.Graph);
        return model.Graph;
    }

    private static bool StatelessSgd(Graph graph) => graph.Node is
        [{ Domain: "com.microsoft", OpType: "SGDOptimizerV2", Input.Count: 3, Attribute.Count: 0 }];

    internal static bool CanReuse(Graph training, Graph optimizer) =>
        StatelessSgd(optimizer) && IsDeterministic(training) &&
        training.Node.Any(n => n.OpType == "InPlaceAccumulatorV2" && n.Input.Count >= 3);

    private static bool IsDeterministic(Graph graph) => !graph.Node.Any(static n =>
        n.OpType is "BatchNormalization" or "Dropout" or "Multinomial" or "Bernoulli" ||
        n.OpType.StartsWith("Random", StringComparison.Ordinal) ||
        n.Attribute.Any(static a => a.Graph is not null || a.Graphs.Count != 0));

    // Sample independence is also a model contract. Reject graph patterns known to invalidate the equivalence.
    private static void VerifyMeanLoss(Graph graph)
    {
        if (graph.Output.Count == 0 || !IsDeterministic(graph))
            throw new NotSupportedException("Synchronous SGD requires deterministic, sample-independent operations.");
        var producer = graph.Node.SingleOrDefault(n => n.Output.FirstOrDefault() == graph.Output[0].Name);
        var valid = producer is { Domain: "" or "ai.onnx" } && producer.OpType switch
        {
            "ReduceMean" => producer.Input.Count == 1 && !producer.Attribute.Any(a => a.Name == "axes"),
            "SoftmaxCrossEntropyLoss" => producer.Input.Count == 2 && producer.Attribute.All(a =>
                a.Name != "ignore_index" && (a.Name != "reduction" || a.StringValue.Span.SequenceEqual("mean"u8))),
            _ => false
        };
        if (!valid)
            throw new NotSupportedException("Synchronous SGD requires a scalar mean loss with one contribution per sample.");
    }

    private static void VerifyGraph(Graph graph, int depth, ref int remaining)
    {
        if (depth > 8 || graph.Node.Count > remaining || graph.Initializer.Count > 65536 ||
            graph.SparseInitializer.Count > 65536 || graph.Output.Count > 4096)
            throw new NotSupportedException("The training graph exceeds local operator or metadata limits.");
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
