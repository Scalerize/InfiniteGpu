using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

/// <summary>Two-dimensional rotary positions in merge-block order, reused across frames of the same size.</summary>
internal sealed class AxialRotation
{
    private readonly Tensor _cos, _sin;
    private readonly int _patches;

    internal AxialRotation(HybridGeometry model, int height, int width, Tensor input)
        : this(model.HeadWidth, model.Theta, model.SpatialMerge, height, width, input) { }

    internal AxialRotation(int headWidth, double theta, int merge, int height, int width, Tensor input,
        bool reverseAxes = false, int offset = 0, bool normalizedCenters = false)
    {
        using var scope = NewDisposeScope();
        if (headWidth < 4 || headWidth % 4 != 0 || !double.IsFinite(theta) || theta < 1 ||
            height < 1 || width < 1 || merge < 1 || height % merge != 0 || width % merge != 0)
            throw new InvalidDataException("Invalid axial position geometry.");
        int bands = headWidth / 4;
        _patches = checked(height * width);
        var host = empty(_patches, 2 * bands, ScalarType.Float32, CPU);
        var angles = MemoryMarshal.Cast<byte, float>(host.bytes);
        var frequencies = new float[bands];
        for (int i = 0; i < bands; ++i) frequencies[i] = (float)Math.Pow(theta, -(double)i / bands);
        int index = 0;
        for (int row = 0; row < height; row += merge)
        for (int col = 0; col < width; col += merge)
        for (int y = row; y < row + merge; ++y)
        for (int x = col; x < col + merge; ++x)
        {
            float rowPosition = Position(y, height);
            float columnPosition = Position(x, width);
            float a = reverseAxes ? columnPosition : rowPosition;
            float b = reverseAxes ? rowPosition : columnPosition;
            for (int i = 0; i < bands; ++i)
            {
                angles[index + i] = frequencies[i] * a;
                angles[index + bands + i] = frequencies[i] * b;
            }
            index += 2 * bands;
        }
        var grid = input.is_cpu() ? host : host.to(input.device);
        _cos = grid.cos().to_type(input.dtype).MoveToOuterDisposeScope();
        _sin = grid.sin().to_type(input.dtype).MoveToOuterDisposeScope();

        float Position(int index, int size) => normalizedCenters
            ? MathF.Tau * (2 * ((checked(index + offset) + .5f) / size) - 1)
            : checked(index + offset);
    }

    private AxialRotation(Tensor cos, Tensor sin, int patches)
    {
        _cos = cos;
        _sin = sin;
        _patches = patches;
    }

    internal AxialRotation Window(int top, int left, int rows, int columns, int width)
    {
        Tensor Slice(Tensor x) => x.view(-1, width, x.size(1)).narrow(0, top, rows).narrow(1, left, columns)
            .reshape(rows * columns, -1);
        return new(Slice(_cos), Slice(_sin), checked(rows * columns));
    }

    internal Tensor RotateRows(Tensor x, int first)
    {
        int rows = checked((int)x.size(1));
        if (first < 0 || first > _patches - rows) throw new InvalidDataException("Invalid axial position range.");
        using var scope = NewDisposeScope();
        var cut = new AxialRotation(_cos.narrow(0, first, rows), _sin.narrow(0, first, rows), rows);
        return cut.Rotate(x).MoveToOuterDisposeScope();
    }

    internal Tensor Rotate(Tensor x)
    {
        using var scope = NewDisposeScope();
        var halves = x.reshape(-1, _patches, x.size(2)).chunk(2, -1);
        var y = cat([halves[0] * _cos - halves[1] * _sin, halves[1] * _cos + halves[0] * _sin], -1);
        return y.view(x.shape).MoveToOuterDisposeScope();
    }
}
