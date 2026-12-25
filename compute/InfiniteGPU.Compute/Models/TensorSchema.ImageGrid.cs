using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private double RotaryBase()
    {
        if (!_config.TryGetProperty("rope_theta", out var rotary))
            return _declared == AxialImageGeometry.Implementation ? 100 : throw new NotSupportedException(TensorProgram.Missing);
        if (rotary.ValueKind != JsonValueKind.Number || !rotary.TryGetDouble(out double theta) || !double.IsFinite(theta) || theta < 1)
            throw new NotSupportedException(TensorProgram.Incomplete);
        return theta;
    }

    private LearnedImageGrid ImageGrid(string stem, int rows, int columns, int width, int registers)
    {
        var table = Shape(stem + "position_embeddings", 3);
        if (table[0] != 1 || table[2] != width) throw new NotSupportedException(TensorProgram.Incomplete);
        if ((long)rows * columns != table[1] - 1) rows = columns = SquareRoot(table[1] - 1);
        return new(rows, columns, ImageOption("interpolate_antialias", registers > 0));
    }

    private int ImageRegisters(string stem, int width)
    {
        int registers = 0;
        if (_tensors.TryGetValue(stem + "register_tokens", out var tokens))
        {
            // Some exporters retain an empty [1,0,H] parameter. It owns no bytes and is
            // deliberately excluded from every stage, including the patch projection.
            if (tokens.Dimensions is not [1, >= 0 and <= int.MaxValue, var dim] || dim != width ||
                (tokens.Dimensions[1] == 0) != (tokens.Length == 0)) throw new NotSupportedException(TensorProgram.Incomplete);
            registers = (int)tokens.Dimensions[1];
        }
        if (_config.TryGetProperty("num_register_tokens", out var count) && count.ValueKind != JsonValueKind.Null &&
            (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int n) || n != registers))
            throw new NotSupportedException(TensorProgram.Incomplete);
        return registers;
    }

    private ImageClassificationHead? ImageHead(int width)
    {
        if (!Has("classifier.weight")) return null;
        var shape = Shape("classifier.weight", 2);
        if (shape[1] != width && shape[1] != 2L * width) throw new NotSupportedException(TensorProgram.Incomplete);
        int classes = (int)shape[0];
        ImageBias("classifier", classes);
        return new(classes, shape[1] != width);
    }
}
