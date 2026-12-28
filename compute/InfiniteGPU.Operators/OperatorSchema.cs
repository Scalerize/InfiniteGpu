namespace InfiniteGPU.Compute.Operators;

public readonly record struct OperatorKey(string Domain, string Name, long Version)
{
    public static OperatorKey Onnx(string domain, string name, long version) =>
        new(domain == "ai.onnx" ? "" : domain, name, version);

    public void Validate()
    {
        if (Domain == null || string.IsNullOrWhiteSpace(Name) || Version < 1)
            throw new InvalidDataException("A versioned operator schema is required.");
    }
}

[Flags]
public enum OperatorEffects { None = 0, State = 1, Random = 2, ControlFlow = 4, Opaque = 8 }
public enum PartitionRule { Whole, Pointwise, Projection, Convolution, Lookup, Reorder, Normalize, Reduce, Attention }
public enum Exchange { None, Concatenate, Sum, Gather, ReduceScatter, AllToAll, Split, Broadcast }

/// <summary>Semantic constraints are independent of the available kernels and of the source model.</summary>
public sealed record OperatorSchema(OperatorKey Key, PartitionRule Rule,
    OperatorEffects Effects = OperatorEffects.None, bool CanPrepare = false);

public interface IOperatorSchemas
{
    OperatorSchema Resolve(OperatorKey key);
}

/// <summary>Specialized rules are optional. An unrecognized operator stays in its original runtime.</summary>
public sealed class OperatorSchemas : IOperatorSchemas
{
    public static IOperatorSchemas Standard { get; } = new OperatorSchemas(BuiltIns());
    private readonly OperatorRegistry<OperatorSchema> _schemas;

    public OperatorSchemas(IEnumerable<OperatorSchema> schemas) =>
        _schemas = new(schemas.Select(s => (s.Key, s)));

    public OperatorSchema Resolve(OperatorKey key) =>
        _schemas.Find(key) ?? new(key, PartitionRule.Whole, OperatorEffects.Opaque);

    internal static IEnumerable<OperatorSchema> BuiltIns()
    {
        foreach (var name in new[] { "MatMul", "Gemm", "MatMulInteger" })
            yield return new(new("", name, name == "MatMulInteger" ? 10 : 1), PartitionRule.Projection);
        yield return new(new("", "QLinearMatMul", 10), PartitionRule.Projection);
        yield return new(new("", "QLinearConv", 10), PartitionRule.Convolution);
        yield return new(new("", "ConvInteger", 10), PartitionRule.Convolution);
        yield return new(new("com.microsoft", "MatMulNBits", 1), PartitionRule.Projection);
        yield return new(new("", "Attention", 23), PartitionRule.Attention);
        foreach (var name in new[] { "Attention", "QAttention", "MultiHeadAttention", "GroupQueryAttention" })
            yield return new(new("com.microsoft", name, 1), PartitionRule.Attention);
        yield return new(new("", "Conv", 1), PartitionRule.Convolution);
        yield return new(new("", "Gather", 1), PartitionRule.Lookup);
        // A partial quantization block computes deterministic scale indices with Range.
        // Only a proven immutable unpacking chain may prepare those indices in advance.
        yield return new(new("", "Range", 11), PartitionRule.Whole);
        foreach (var name in new[] { "Constant", "Identity", "Transpose", "Cast" })
            yield return new(new("", name, 1), PartitionRule.Reorder, CanPrepare: true);
        // Keep a constant dequantization with the first consumer of its expanded
        // matrix. A live scale, zero point or activation still prevents preparation.
        yield return new(new("", "DequantizeLinear", 10), PartitionRule.Whole, CanPrepare: true);
        foreach (var name in new[] { "Reshape", "Slice", "Squeeze", "Unsqueeze", "Expand", "Concat", "Split", "Flatten" })
            yield return new(new("", name, 1), PartitionRule.Reorder);
        foreach (var name in new[] { "Add", "Sub", "Mul", "Div", "Relu", "Sigmoid", "Tanh", "Exp", "Log", "Sqrt", "Erf", "Where" })
            yield return new(new("", name, 1), PartitionRule.Pointwise);
        foreach (var name in new[] { "Softmax", "LogSoftmax", "BatchNormalization", "LayerNormalization", "InstanceNormalization" })
            yield return new(new("", name, 1), PartitionRule.Normalize);
        foreach (var name in new[] { "ReduceSum", "ReduceMean", "ReduceMax", "ReduceMin", "ReduceProd" })
            yield return new(new("", name, 1), PartitionRule.Reduce);
        foreach (var name in new[] { "Dropout", "RandomNormal", "RandomNormalLike", "RandomUniform", "RandomUniformLike", "Bernoulli", "Multinomial" })
            yield return new(new("", name, 1), PartitionRule.Whole, OperatorEffects.Random);
        foreach (var name in new[] { "Loop", "If", "Scan" })
            yield return new(new("", name, 1), PartitionRule.Whole, OperatorEffects.ControlFlow);
    }
}
