using System.Collections.Immutable;

namespace InfiniteGPU.Compute.Operators;

public enum FeatureLayout { OrderedKeys, Indexed, Vocabulary, LabeledRows }

/// <summary>Bind labels at the model boundary. Only the numeric matrix needs a device allocation.</summary>
public sealed class FeatureProjection
{
    public FeatureLayout Layout { get; }
    public ScalarType KeyType { get; }
    public ScalarType InputType { get; }
    public ScalarType OutputType { get; }
    public int Columns { get; }
    public ImmutableArray<ModelElement> Keys { get; }

    public FeatureProjection(FeatureLayout layout, ScalarType keyType, ScalarType inputType,
        ScalarType outputType, ImmutableArray<ModelElement> keys, int columns)
    {
        if (keyType is not (ScalarType.Int64 or ScalarType.String) || columns is < 0 or > CollectionValue.Limit ||
            inputType is not (ScalarType.Float32 or ScalarType.Float64 or ScalarType.Int64 or ScalarType.String) ||
            keys.IsDefault || keys.Length > CollectionValue.Limit ||
            keys.Any(key => key.Type != keyType || key.TensorOrdinal.HasValue))
            throw Invalid();

        switch (layout)
        {
            case FeatureLayout.OrderedKeys:
            case FeatureLayout.Indexed:
                if ((layout == FeatureLayout.OrderedKeys) != (columns == 0) || !keys.IsEmpty ||
                    keyType != ScalarType.Int64 || inputType is not (ScalarType.Float32 or ScalarType.String) ||
                    outputType is not (ScalarType.Float32 or ScalarType.Int64 or ScalarType.String)) throw Invalid();
                break;
            case FeatureLayout.Vocabulary:
            case FeatureLayout.LabeledRows:
                if (columns == 0 || keys.Length != columns || inputType != outputType ||
                    layout == FeatureLayout.LabeledRows &&
                    (inputType != ScalarType.Float32 || keys.Distinct().Count() != columns)) throw Invalid();
                // Repeated vocabulary entries select the same value into several columns.
                _ = new CollectionValue(keys);
                break;
            default: throw Invalid();
        }

        (Layout, KeyType, InputType, OutputType, Keys, Columns) =
            (layout, keyType, inputType, outputType, keys, columns);
    }

    private static NotSupportedException Invalid() => new("Unsupported feature map layout.");
}
