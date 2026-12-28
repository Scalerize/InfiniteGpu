using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Formats.Onnx;

public static partial class OnnxOperations
{
    internal const string EstimatorDomain = "ai.onnx.ml";
    internal const string TrainingDomain = "ai.onnx.preview.training";

    // Compositions bind to a sequence of typed operations, not to one enum member.
    // The graph importer checks the concrete rank, element types, attributes and output contract.
    public static string? AdapterName(LibrarySchema schema) => Kind(schema)?.ToString() ??
        (HasHistoricalConversion(schema) ? "Conversion_" + schema.Name : null) ??
        (IsFeatureProjection(schema) ? "Collection_" + schema.Name : null) ??
        (IsDecoder(schema) ? "Boundary_ImageDecoder" : null) ??
        (IsStructural(schema) ? "Structure_" + schema.Name : IsComposition(schema) ? "Program_" + schema.Name : null);

    // These five signatures were retired by ONNX. They remain invalid as direct
    // kernel invocations. The graph importer can convert their exact source semantics.
    internal static bool HasHistoricalConversion(LibrarySchema schema) =>
        schema is { Deprecated: true, WritesState: false, Since: int version } &&
        (schema.Domain, schema.Name, version) is ("", "Scatter", 11) or ("", "Upsample", 10) or
            ("", "GroupNormalization", 18) or (EstimatorDomain, "TreeEnsembleClassifier" or "TreeEnsembleRegressor", 5) &&
        ReferenceEquals(schema, LibrarySchemas.Standard.Onnx(new(schema.Domain, schema.Name, version)));

    internal static bool IsComposition(LibrarySchema schema)
    {
        if (schema is not { Since: int version, Deprecated: false, WritesState: false } ||
            schema.Domain is not ("" or EstimatorDomain or TrainingDomain) ||
            !ReferenceEquals(schema, LibrarySchemas.Standard.Onnx(new(schema.Domain, schema.Name, version)))) return false;
        return (schema.Domain, schema.Name, version) switch
        {
            ("", "TfIdfVectorizer", 9) => true,
            ("", "RegexFullMatch" or "StringConcat" or "StringSplit", 20) => true,
            ("", "StringNormalizer", 10) => true,
            (EstimatorDomain, "CategoryMapper" or "LabelEncoder", 1) => true,
            (TrainingDomain, "Adagrad" or "Adam" or "Momentum" or "Gradient", 1) => true,
            (EstimatorDomain, "Binarizer" or "Imputer" or "Normalizer" or "Scaler" or "FeatureVectorizer" or
                "LinearRegressor" or "LinearClassifier" or "OneHotEncoder" or "ArrayFeatureExtractor" or
                "SVMClassifier" or "SVMRegressor", 1) => true,
            (EstimatorDomain, "TreeEnsembleClassifier" or "TreeEnsembleRegressor", 1 or 3) => true,
            (EstimatorDomain, "TreeEnsemble", 5) => true,
            (EstimatorDomain, "LabelEncoder", 2 or 4) => true,
            _ => false
        };
    }
}
