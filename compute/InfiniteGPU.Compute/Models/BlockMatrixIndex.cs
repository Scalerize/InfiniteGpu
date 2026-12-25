using System.Text.Json;

namespace InfiniteGPU.Compute.Models;

/// <summary>Bind scales before placement so a weight and its side tensors always travel together.</summary>
public sealed class BlockMatrixIndex
{
    private readonly Dictionary<string, BlockMatrix> _members = new(StringComparer.Ordinal);

    public static bool PackedRow(WeightSlice tensor) =>
        tensor.DType == "U32" && tensor.Name.EndsWith(".weight", StringComparison.Ordinal);

    public static bool NeedsConfiguration(WeightSlice tensor) => PackedRow(tensor) || ByteCheckpoint.IsWeight(tensor);

    public BlockMatrixIndex(IReadOnlyCollection<WeightSlice> tensors, JsonElement? description = null)
    {
        if (description == null && !tensors.Any(BlockMatrix.IsCompressed)) return;
        var index = tensors.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var bytes = description == null ? null : ByteCheckpoint.Open(description.Value, index);
        foreach (var values in tensors)
        {
            BlockMatrix matrix;
            if (bytes != null && ByteCheckpoint.IsWeight(values))
            {
                var (logical, packing) = bytes.Bind(values);
                matrix = BlockMatrix.Grouped(packing.Physical(logical), name => index.TryGetValue(name, out var item)
                    ? item : throw new InvalidDataException(TensorProgram.Incomplete));
            }
            else if (description is { } config && PackedRow(values))
            {
                var (logical, packing) = GroupedPacking.ReadRows(config, values, index);
                matrix = BlockMatrix.Grouped(packing.Physical(logical), name => index[name]);
                if (matrix.Biases != null) _members.Add(matrix.Biases.Name, matrix);
            }
            else
            {
                if (!BlockMatrix.IsCompressed(values)) continue;
                if (values.DType == "U8" && !index.ContainsKey(values.Name + "_scale") &&
                    !index.ContainsKey(values.Name + "_scale_2")) continue;
                matrix = BlockMatrix.Bind(values, name => index.GetValueOrDefault(name));
            }
            _members.Add(values.Name, matrix);
            _members.Add(matrix.Scales.Name, matrix);
            if (matrix.GlobalScale != null) _members.Add(matrix.GlobalScale.Name, matrix);
            if (matrix.InputScale != null) _members.Add(matrix.InputScale.Name, matrix);
        }
    }

    public BlockMatrix? For(string name) => _members.GetValueOrDefault(name);

    internal ProjectionStorage Encoding(WeightSlice tensor)
    {
        if (For(tensor.Name) is { } compressed)
        {
            if (compressed.Packing != null) throw new NotSupportedException(TensorProgram.Incomplete);
            if (compressed.Encoding == BlockEncoding.MxFp8) return ProjectionStorage.MxFp8;
            if (compressed.InputScale != null)
            {
                return (compressed.GlobalScale!.Dimensions.Length, compressed.InputScale.Dimensions.Length) switch
                {
                    (0, 0) => ProjectionStorage.NvFp4WithInput,
                    (1, 1) => ProjectionStorage.NvFp4WithVectorInput,
                    (0, 1) => ProjectionStorage.NvFp4ScalarWithVectorInput,
                    _ => ProjectionStorage.NvFp4VectorWithScalarInput
                };
            }
            return compressed.GlobalScale!.Dimensions.Length == 0 ?
                ProjectionStorage.NvFp4Scalar : ProjectionStorage.NvFp4Vector;
        }
        return tensor.DType switch
        {
            "F32" => ProjectionStorage.Float, "F16" => ProjectionStorage.Half, "BF16" => ProjectionStorage.BFloat,
            _ => throw new NotSupportedException(TensorProgram.Incomplete)
        };
    }
}
