using System;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class MicroBatches
{
    private static void QuantizationRows(RowPorts ports)
    {
        ports.Arity(2, 3);
        ports.SharedFrom(1);
        var scale = ports.Dims(1);
        if (ports.Has(2) && !ports.Dims(2).AsSpan().SequenceEqual(scale)) throw Unsupported();
        if (ports.Attr("block_size") != 0) throw Unsupported();
        if (scale is [] or [1]) return;
        // An axis vector is indexed by the original feature or channel.
        // On row zero even a fixed vector would restart at every shard.
        int axis = Axis(ports.Attr("axis", 1), ports.Dims(0).Length);
        if (ports.Key.Version < 13 || axis == 0 || scale is not [var extent] || extent != ports.Dims(0)[axis])
            throw Unsupported();
    }

    private static void QuantizedProductRows(RowPorts ports)
    {
        QuantizedFactors(ports);
        if (ports.State(3) != default ||
            Projection(ports.Graph, ports.States, ports.Node, ports.Output, 3) != new Flow(Kind.Data, 0))
            throw Unsupported();
    }

    private static void QuantizedBinaryRows(RowPorts ports)
    {
        QuantizedFactors(ports);
        if (ports.State(3) != default) ports.SameRows(3);
        else ports.Vector(3, ports.Dims(0)[^1]);
    }

    private static void QuantizedFactors(RowPorts ports)
    {
        // A/scale/zero, B/scale/zero, output scale/zero.
        bool conv = ports.Key.Name == "QLinearConv";
        ports.Arity(8, conv ? 9 : 8);
        ports.Scalar(1);
        ports.Scalar(2);
        ports.Scalar(6);
        ports.Scalar(7);
        if (conv || ports.Key.Name == "QLinearMatMul")
        {
            // Each output channel uses its own immutable quantization pair.
            // A channel count equal to the sample count is still a shared axis.
            if (!ports.Has(4) || !ports.Has(5) || ports.State(4) != default || ports.State(5) != default ||
                !WeightQuantization.TryAxis(conv, ports.Dims(3), ports.Dims(4), ports.Dims(5), out _))
                throw Unsupported();
            return;
        }
        ports.Scalar(4);
        ports.Scalar(5);
    }

    private static void IntegerImageRows(RowPorts ports)
    {
        ports.Arity(2, 4);
        if (ports.Dims(0).Length < 3 || !ports.Has(1) || ports.State(1) != default) throw Unsupported();
        if (ports.Has(2)) ports.Scalar(2);
        if (ports.Has(3)) ports.Scalar(3);
    }

    private static void QuantizedImageRows(RowPorts ports)
    {
        if (ports.Dims(0).Length < 3) throw Unsupported();
        if (ports.Key.Name == "QLinearConv")
        {
            QuantizedFactors(ports);
            if (ports.State(3) != default) throw Unsupported();
            if (ports.Has(8)) ports.Vector(8, ports.Dims(3)[0]);
        }
        else
        {
            ports.Arity(5, 5);
            if (ports.Attr("channels_last") != 0) throw Unsupported();
            for (int i = 1; i <= 4; ++i) ports.Scalar(i);
        }
    }

    private static void QuantizedSoftmaxRows(RowPorts ports)
    {
        ports.Arity(5, 5);
        if (Axis(ports.Attr("axis", 1), ports.Dims(0).Length) == 0) throw Unsupported();
        for (int i = 1; i <= 4; ++i) ports.Scalar(i);
    }
}
