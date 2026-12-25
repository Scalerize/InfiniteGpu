using System.Runtime.InteropServices;
using System.Text;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Stream a binary 3D Gaussian splat PLY. Only a tile of shape, appearance and output
/// rows is resident, even when the file contains millions of vertices.</summary>
internal sealed class LiToPly(StageContext stage, LiToConfiguration config, LiToPerceiver network)
{
    internal PipelineReply Write(Tensor? points, Tensor? features)
    {
        int cells = checked((int)(points?.size(0) ?? 0));
        int vertices = checked(cells * config.Expansion);
        byte[] header = Encoding.ASCII.GetBytes(config.VertexHeader(vertices));
        long length = checked(header.Length + (long)vertices * config.VertexBytes);
        using var output = PlyFile.Open(stage, length);
        output.Write(header);
        var tile = GC.AllocateUninitializedArray<byte>(checked(Math.Min(cells, network.Tiles.Point) * config.Expansion * config.VertexBytes));
        for (int first = 0; first < cells; first += network.Tiles.Point)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope();
            int rows = Math.Min(network.Tiles.Point, cells - first);
            var positions = points!.narrow(0, first, rows);
            var query = features!.narrow(0, first, rows);
            var shape = network.Head(query, "gs_output_shape_mlp").contiguous();
            var colour = network.Head(query, "gs_output_color_mlp").contiguous();
            if (!isfinite(shape).all().item<bool>() || !isfinite(colour).all().item<bool>())
                throw new InvalidDataException("Non-finite Gaussian parameters.");
            var bytes = tile.AsSpan(0, checked(rows * config.Expansion * config.VertexBytes));
            Encode(MemoryMarshal.Cast<byte, float>(positions.bytes), MemoryMarshal.Cast<byte, float>(shape.bytes),
                MemoryMarshal.Cast<byte, float>(colour.bytes), MemoryMarshal.Cast<byte, float>(bytes));
            output.Write(bytes);
        }
        if (output.Position != length) throw new InvalidDataException("Incomplete Gaussian geometry.");
        return new(Format: "ply");
    }

    internal void Encode(ReadOnlySpan<float> centres, ReadOnlySpan<float> shape, ReadOnlySpan<float> colour,
        Span<float> destination)
    {
        int rowLength = config.VertexBytes / sizeof(float);
        int chroma = config.ColourWidth;
        int harmonics = config.Harmonics;
        int cursor = 0;
        for (int cell = 0; cell < centres.Length; cell += 3)
        {
            for (int copy = 0; copy < config.Expansion; ++copy, ++cursor)
            {
                var s = shape.Slice(cursor * 10, 10);
                var rgb = colour.Slice(cursor * chroma, chroma);
                var row = destination.Slice(cursor * rowLength, rowLength);
                row.Slice(3, 3).Clear(); // Gaussian splats have no vertex normals.
                for (int axis = 0; axis < 3; ++axis)
                {
                    float delta = 2f / (1f + MathF.Exp(-s[axis])) - 1f;
                    row[axis] = centres[cell + axis] + config.RegionScale * delta;
                    row[6 + axis] = rgb[1 + axis];
                    // The head is coefficient-major. The PLY stores all coefficients of one colour at a time.
                    for (int h = 1; h < harmonics; ++h)
                        row[9 + axis * (harmonics - 1) + h - 1] = rgb[1 + h * 3 + axis];
                    float scale = config.Scale / (1f + MathF.Exp(-s[7 + axis]));
                    float variance = scale * scale + config.MinimumScale * config.MinimumScale;
                    row[rowLength - 7 + axis] = .5f * MathF.Log(MathF.Max(float.Epsilon, variance));
                }
                // The PLY stores the logit. Avoid a sigmoid followed by its inverse near saturation.
                row[^8] = rgb[0] + config.OpacityBias;
                float norm = MathF.Sqrt(s[3] * s[3] + s[4] * s[4] + s[5] * s[5] + s[6] * s[6]);
                float inverse = 1 / MathF.Max(1e-12f, norm);
                for (int i = 0; i < 4; ++i) row[rowLength - 4 + i] = s[i + 3] * inverse;
            }
        }
    }
}
