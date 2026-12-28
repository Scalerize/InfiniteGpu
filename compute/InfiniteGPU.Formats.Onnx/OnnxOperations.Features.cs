using System.Collections.Immutable;
using System.Text;
using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using Onnx;
using Field = Onnx.AttributeProto.Types.AttributeType;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    private static readonly UTF8Encoding LabelEncoding = new(false, true);

    private static bool IsFeatureProjection(LibrarySchema schema) =>
        schema is { Domain: EstimatorDomain, Since: 1, Name: "CastMap" or "DictVectorizer" or "ZipMap",
            Deprecated: false, WritesState: false } &&
        ReferenceEquals(schema, LibrarySchemas.Standard.Onnx(new(EstimatorDomain, schema.Name, 1)));

    /// <summary>Bind the non-tensor side of a model using its declared map key and element types.
    /// This operation stays with the caller. Numeric tensors retain the ordinary placement policy.</summary>
    public static FeatureProjection BindFeatures(NodeProto node, int opset, ScalarType key, ScalarType element)
    {
        if (node.Domain != EstimatorDomain || opset < 1 ||
            LibrarySchemas.Standard.Onnx(new(node.Domain, node.OpType, opset)) is not { } schema ||
            !IsFeatureProjection(schema)) throw InvalidFeatures();
        schema.CheckCall(node.Input, node.Output, node.Attribute.Select(a => a.Name));
        if (node.Input[0] == node.Output[0] || node.Attribute.Any(a => a.RefAttrName.Length != 0 ||
            !schema.Attributes.Any(f => f.Name == a.Name))) throw InvalidFeatures();

        if (node.OpType == "CastMap")
        {
            var form = Option("map_form", "DENSE") switch
            {
                "DENSE" => FeatureLayout.OrderedKeys,
                "SPARSE" => FeatureLayout.Indexed,
                _ => throw InvalidFeatures()
            };
            var output = Option("cast_to", "TO_FLOAT") switch
            {
                "TO_FLOAT" => ScalarType.Float32,
                "TO_INT64" => ScalarType.Int64,
                "TO_STRING" => ScalarType.String,
                _ => throw InvalidFeatures()
            };
            int width = node.Attribute.FirstOrDefault(a => a.Name == "max_map") switch
            {
                null => 1,
                { Type: Field.Int, HasI: true, I: > 0 and <= CollectionValue.Limit } attr => (int)attr.I,
                _ => throw InvalidFeatures()
            };
            return new(form, key, element, output, [], form == FeatureLayout.Indexed ? width : 0);
        }

        bool zip = node.OpType == "ZipMap";
        if (!zip && (key, element) is (ScalarType.Int64, ScalarType.Int64) or
            (ScalarType.String, ScalarType.String)) throw InvalidFeatures();
        if (node.Attribute is not [var labels]) throw InvalidFeatures();
        ImmutableArray<ModelElement> keys = (key, labels.Type, labels.Name) switch
        {
            (ScalarType.Int64, Field.Ints, "classlabels_int64s" or "int64_vocabulary")
                when labels.Ints.Count <= CollectionValue.Limit =>
                [.. labels.Ints.Select(n => new ModelElement(new ScalarValue(n)))],
            (ScalarType.String, Field.Strings, "classlabels_strings" or "string_vocabulary")
                when labels.Strings.Count <= CollectionValue.Limit =>
                [.. labels.Strings.Select(s => new ModelElement(DecodeLabel(s)))],
            _ => throw InvalidFeatures()
        };
        return new(zip ? FeatureLayout.LabeledRows : FeatureLayout.Vocabulary, key, element, element, keys, keys.Length);

        string Option(string name, string fallback) => node.Attribute.FirstOrDefault(a => a.Name == name) switch
        {
            null => fallback,
            { Type: Field.String, HasS: true } value => DecodeLabel(value.S),
            _ => throw InvalidFeatures()
        };
    }

    private static string DecodeLabel(ByteString value)
    {
        if (value.Length > 4 * TextValue.MaximumCharacters) throw InvalidFeatures();
        try { return LabelEncoding.GetString(value.Span); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid feature label.", error); }
    }

    private static NotSupportedException InvalidFeatures() => new("Unsupported ONNX feature map.");
}
