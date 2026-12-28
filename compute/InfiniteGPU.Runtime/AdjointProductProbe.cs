using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Runtime;

internal static class AdjointProductProbe
{
    internal static ProbeKind Of(PortableOperation op) => op switch
    {
        TemporalConvolution => Key(op.Kind, 1, 0, temporal: true),
        ConvolutionGradient c => Key(op.Kind, c.Window.Axes.Length, c.Projection, c.Temporal, c.Window.Groups != 1),
        ProductGradient p => Key(op.Kind, 0, p.Projection, linear: p.Linear),
        _ => throw new InvalidDataException("Unknown projection.")
    };

    private static ProbeKind Key(OperationKind kind, int rank, int projection, bool temporal = false,
        bool grouped = false, bool linear = false) => new(kind, ScalarType.Float32)
    {
        SpatialRank = rank, AdjointPort = projection, TimeMajor = temporal, GroupedAdjoint = grouped, DenseLayer = linear
    };

    internal static IEnumerable<ProbeKind> Cases(OperationKind op)
    {
        if (op == OperationKind.Conv)
        {
            yield return Key(op, 1, 0, temporal: true);
            yield break;
        }
        for (int output = 0; output < 3; ++output)
        {
            if (op == OperationKind.ProductGradient)
            {
                if (output < 2) yield return Key(op, 0, output);
                yield return Key(op, 0, output, linear: true);
                continue;
            }
            yield return Key(op, 1, output, temporal: true);
            for (int rank = 1; rank <= 3; ++rank)
            {
                yield return Key(op, rank, output);
                yield return Key(op, rank, output, grouped: true);
            }
        }
    }

    internal static TensorRegion Build(ProbeKind key, int side)
    {
        int length = Math.Clamp(side, 3, 32);
        TensorSpec Spec(params long[] shape) => new(ScalarType.Float32, shape);
        TensorSpec[] inputs;
        PortableOperation op;
        if (key.Operation == OperationKind.ProductGradient)
        {
            int m = Math.Clamp(side, 2, 128);
            inputs = [Spec(m, m), Spec(m, m), Spec(m, m)];
            op = new ProductGradient(key.DenseLayer, key.AdjointPort);
        }
        else if (key.TimeMajor)
        {
            var temporal = new TemporalConvolution(1);
            inputs = [Spec(length, 2, 1), Spec(3, 1, 1), Spec(1)];
            op = temporal;
            if (key.Operation != OperationKind.Conv)
            {
                inputs = [Spec(length, 2, 1), ..inputs];
                op = new ConvolutionGradient(temporal.Window, key.AdjointPort, true);
            }
        }
        else
        {
            int g = key.GroupedAdjoint ? 2 : 1;
            var filter = Enumerable.Repeat(1L, key.SpatialRank).ToArray();
            var dims = Enumerable.Repeat((long)length, key.SpatialRank).ToArray();
            var x = Spec([1, g, ..dims]);
            inputs = [x, x, Spec([g, 1, ..filter])];
            op = new ConvolutionGradient(new(key.SpatialRank, g, true, [], [], []), key.AdjointPort);
        }
        return new(inputs, [new(op, [.. Enumerable.Range(0, inputs.Length)])], [inputs.Length], 2 << 20);
    }

    internal static (byte[][] Inputs, byte[] Expected) Data(TensorRegion program, int seed)
    {
        var data = program.Values.Take(program.InputCount).Select(spec => new byte[spec.Bytes]).ToArray();
        byte[] expected = new byte[program.Values[^1].Bytes];
        float v = (seed & 1) == 1 ? -1 : 1;
        foreach (var bytes in data) MemoryMarshal.Cast<byte, float>(bytes).Fill(v);
        var values = MemoryMarshal.Cast<byte, float>(expected);
        if (program.Steps[0].Operation is ProductGradient matrix)
            values.Fill(program.Values[0].Dimensions[0] * (matrix.Projection == 2 ? v : 1));
        else if (program.Steps[0].Operation is TemporalConvolution)
        {
            values.Fill(3 + v);
            values[..2].Fill(2 + v);
            values[^2..].Fill(2 + v);
        }
        else
        {
            var gradient = (ConvolutionGradient)program.Steps[0].Operation;
            int volume = data[0].Length / sizeof(float) / (int)gradient.Window.Groups;
            if (gradient.Projection == 2) values.Fill(volume * v);
            else if (!gradient.Temporal) values.Fill(gradient.Projection == 0 ? 1 : volume);
            else if (gradient.Projection == 1)
            {
                values[0] = values[2] = volume - 2;
                values[1] = volume;
            }
            else
            {
                values.Fill(3);
                values[..2].Fill(2);
                values[^2..].Fill(2);
            }
        }
        return (data, expected);
    }
}
