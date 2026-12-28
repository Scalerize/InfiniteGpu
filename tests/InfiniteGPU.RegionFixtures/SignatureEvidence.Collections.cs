using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;

namespace InfiniteGPU.TestHost;

public sealed partial class SignatureEvidence
{
    public void Collection(LibrarySchema schema, CollectionValue[] inputs, CollectionResult result)
    {
        if (_ids.Count == 0) return;
        var operation = AtenOperations.BindCollection(schema, inputs);
        string outputs = result.Updated is { } updated ? $"{result.Value.Kind} {updated.Kind}" : result.Value.Kind.ToString();
        Managed(schema, "ManagedCollection", operation.Function.ToString(),
            string.Join(" ", inputs.Select(v => v.Kind)), outputs, writer =>
            {
                WriteCollection(writer, result.Value);
                writer.Write(result.Updated.HasValue);
                if (result.Updated is { } state) WriteCollection(writer, state);
            });
    }

    public void Features(LibrarySchema schema, FeatureProjection plan, params CollectionValue[] rows)
    {
        if (_ids.Count == 0) return;
        if (InfiniteGPU.Formats.Onnx.OnnxOperations.AdapterName(schema) != "Collection_" + schema.Name ||
            rows.Length == 0 || rows.Any(row => row.Kind !=
                (plan.Layout == FeatureLayout.LabeledRows ? CollectionKind.Map : CollectionKind.List)))
            throw new InvalidDataException("A feature projection has no result.");
        string input = plan.Layout == FeatureLayout.LabeledRows ? "Matrix" : "Map";
        Managed(schema, "ManagedCollection", schema.Name, input + " " + plan.InputType,
            rows[0].Kind + " " + plan.OutputType, writer =>
            {
                writer.Write(rows.Length);
                foreach (var row in rows) WriteCollection(writer, row);
            });
    }

    private static void WriteCollection(BinaryWriter writer, CollectionValue value)
    {
        writer.Write((byte)value.Kind);
        if (value.Kind == CollectionKind.None) return;
        if (value.Kind == CollectionKind.Scalar) Element(writer, value.Element);
        else if (value.Kind == CollectionKind.List)
        {
            writer.Write(value.Items.Length);
            foreach (var item in value.Items) Element(writer, item);
        }
        else
        {
            writer.Write(value.Entries.Length);
            foreach (var (key, entry) in value.Entries) { Element(writer, key); Element(writer, entry); }
        }
    }

    private static void Element(BinaryWriter writer, ModelElement item)
    {
        writer.Write((byte)item.Type);
        switch (item.Type)
        {
            case ScalarType.Unknown when item.TensorOrdinal is int slot: writer.Write(slot); break;
            case ScalarType.String: writer.Write(item.Text!); break;
            case ScalarType.Bool: writer.Write(item.Numeric.Boolean); break;
            case ScalarType.Int64: writer.Write(item.Numeric.Integer); break;
            case ScalarType.Float64: writer.Write(item.Numeric.Real); break;
            case ScalarType.Complex128:
                writer.Write(item.Numeric.Number.Real);
                writer.Write(item.Numeric.Number.Imaginary);
                break;
            default: throw new InvalidDataException("Invalid model element.");
        }
    }
}
