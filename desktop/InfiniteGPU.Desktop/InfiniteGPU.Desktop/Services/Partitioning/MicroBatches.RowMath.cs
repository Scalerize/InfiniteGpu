using System;
using System.Linq;
using InfiniteGPU.Compute.Operators;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static partial class MicroBatches
{
    private static void ActivationRows(RowPorts ports)
    {
        ports.Arity(ports.Key.Name == "BiasGelu" ? 2 : 1, ports.Key.Name == "Gelu" ? 1 : 2);
        ports.SharedFrom(1);
        if (ports.Has(1)) ports.Vector(1, ports.Dims(0)[^1]);
    }

    private static void NormalizationRows(RowPorts ports)
    {
        var shape = ports.Dims(0);
        if (Axis(ports.Attr("axis", -1), shape.Length) != shape.Length - 1) throw Unsupported();
        int scale = ports.Key.Name == "RMSNormalization" ? 1 : 2;
        ports.Arity(scale + 1, scale == 1 ? 2 : ports.Key.Name == "SkipLayerNormalization" ? 5 : 4);
        if (scale == 2) ports.SameRows(1);
        ports.SharedFrom(scale);
        ports.Vector(scale, shape[^1]);
        for (int i = scale + 1; i < ports.Node.Input.Count; ++i)
            if (ports.Has(i)) ports.Vector(i, shape[^1]);
    }

    private static void GroupRows(RowPorts ports)
    {
        ports.Arity(3, 3);
        var dims = ports.Dims(0);
        long groups = ports.Attr("num_groups");
        if (dims.Length < 3 || groups < 1 || dims[1] % groups != 0) throw Unsupported();
        long length = ports.Key.Version < 21 ? groups : dims[1];
        ports.Vector(1, length);
        ports.Vector(2, length);
    }

    private static void EmbeddingRows(RowPorts ports)
    {
        ports.Arity(7, 9);
        if (ports.Dims(0).Length != 2) throw Unsupported();
        if (ports.Has(1)) ports.SameRows(1);
        for (int i = 2; i < 7; i++)
            if (ports.Has(i) && ports.State(i) != default) throw Unsupported();
        if (ports.Has(7)) ports.SameRows(7);
        if (ports.Has(8)) ports.SameRows(8);
    }

    private static void MatrixRows(RowPorts ports)
    {
        ports.SharedFrom(1);
        if (ports.Attr("transA") != 0 || ports.Attr("transBatchA") != 0 ||
            ports.Attr("transBatchB") != 0 || ports.Attr("transB") is < 0 or > 1)
            throw Unsupported();
        switch (ports.Key.Name)
        {
            case "MatMulNBits":
                // ProjectionSize has already checked the block geometry, scales,
                // zero points and optional bias. Do not infer independence for a
                // kernel which quantizes the activations at run time.
                ports.Arity(3, 6);
                if (!FourBitProjection.Supports(ports.Key, ports.Node)) throw Unsupported();
                return;
            case "FusedMatMul":
                ports.Arity(2, 2);
                break;
            case "FusedGemm":
                ports.Arity(2, 3);
                VerifyPointwiseActivation(ports);
                if (ports.Has(2)) ports.Vector(2, ports.Output.Layout.Dimensions[^1]);
                break;
            case "MatMulIntegerToFloat":
                ports.Arity(4, 7);
                ports.Scalar(2);
                ports.Scalar(3);
                if (ports.Has(4)) ports.Scalar(4);
                if (ports.Has(5)) ports.Scalar(5);
                if (ports.Has(6)) ports.Vector(6, ports.Output.Layout.Dimensions[^1]);
                break;
        }
        SharedMatrix(ports, 1, ports.Attr("transB") != 0);
    }

    private static void SharedMatrix(RowPorts ports, int slot, bool transpose)
    {
        // With a shared rank-two RHS, row zero is a free M axis or
        // a batch prefix. A contracted K or a second batch cannot enter it.
        var rhs = ports.Dims(slot);
        var product = ProjectionPartition.Linear(ProjectionAxis.Contracted, transpose);
        if (rhs.Length != 2 || ports.State(slot) != default ||
            rhs[product.WeightAxis] != ports.Dims(0)[^1] ||
            !ports.Dims(0).AsSpan()[..^1].SequenceEqual(ports.Output.Layout.Dimensions.AsSpan()[..^1]))
            throw Unsupported();
    }

    private static void ConvolutionRows(RowPorts ports)
    {
        VerifyPointwiseActivation(ports);
        ports.Arity(2, 3);
        if (ports.Dims(0).Length < 3) throw Unsupported();
        ports.SharedFrom(1);
        if (ports.Has(2)) ports.Vector(2, ports.Dims(1)[0]);
    }

    private static void VerifyPointwiseActivation(RowPorts ports)
    {
        var activation = ports.Node.Attribute.FirstOrDefault(a => a.Name == "activation")?.S.ToStringUtf8();
        if (activation is not (null or "" or "Relu")) throw Unsupported();
    }
}
