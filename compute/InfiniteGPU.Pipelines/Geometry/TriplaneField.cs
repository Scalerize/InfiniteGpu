using System.Numerics;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static InfiniteGPU.Compute.Models.TriplaneConfiguration;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Sample XY, XZ and YZ continuously. The field consumes coordinates in [-1, 1];
/// the output writer applies the physical scene radius to the resulting surface.</summary>
internal sealed partial class TriplaneField(ModelWeights weights, RadianceField field, Tensor planes, int side, int tile,
    CancellationToken ct)
{
    internal int Tile => tile;

    internal void Colours(ReadOnlySpan<Vector3> positions, Span<Vector3> colours)
    {
        if (positions.Length > tile || positions.Length != colours.Length) throw new ArgumentOutOfRangeException();
        using var scope = NewDisposeScope();
        var hidden = Sample(positions);
        var rgb = Network(hidden, true).sigmoid().contiguous();
        MemoryMarshal.Cast<byte, Vector3>(rgb.bytes).CopyTo(colours);
    }

    internal Tensor Sample(ReadOnlySpan<Vector3> positions)
    {
        using var scope = NewDisposeScope();
        int n = positions.Length;
        var grid = empty(3, 1, n, 2, ScalarType.Float32);
        var rows = MemoryMarshal.Cast<byte, Vector2>(grid.bytes);
        for (int i = 0; i < n; ++i)
        {
            var p = positions[i];
            rows[i] = new(p.X, p.Y);
            rows[i + n] = new(p.X, p.Z);
            rows[i + n * 2] = new(p.Y, p.Z);
        }
        var values = nn.functional.grid_sample(planes, grid, align_corners: false).squeeze(2);
        var input = field.Reduction == "concat" ? values.flatten(0, 1) : values.mean([0L]);
        return weights.Linear(input.transpose(0, 1), Decoder + "0").MoveToOuterDisposeScope();
    }

    // Consume a first-layer projection, with its bias already applied. The density pass
    // needs just one row of the final matrix, the vertex buffer only the remaining three.
    private Tensor Network(Tensor input, bool colour)
    {
        using var scope = NewDisposeScope();
        var state = input;
        for (int i = 1; i <= field.Layers; ++i)
        {
            ct.ThrowIfCancellationRequested();
            using var step = NewDisposeScope();
            var active = field.Activation == "silu" ? nn.functional.silu(state, true) : nn.functional.relu(state, true);
            string key = Decoder + (i * 2);
            var next = i < field.Layers ? weights.Linear(active, key) :
                weights.ProjectRows(active, key, colour ? 1 : 0, colour ? 3 : 1);
            state.Dispose();
            state = next.MoveToOuterDisposeScope();
        }
        return state.MoveToOuterDisposeScope();
    }

    private float Density(float raw)
    {
        float value = raw + field.Offset;
        if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite field density.");
        return field.Density switch
        {
            "exp" or "trunc_exp" => MathF.Min(float.MaxValue, MathF.Exp(value)),
            "relu" => MathF.Max(0, value),
            "softplus" => MathF.Max(0, value) + MathF.Log(1 + MathF.Exp(-MathF.Abs(value))),
            _ => throw new InvalidDataException("Unknown field transfer function.")
        };
    }
}
