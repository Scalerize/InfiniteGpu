using System;
using System.Linq;
using global::Onnx;
using Dimension = global::Onnx.TensorShapeProto.Types.Dimension;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class PortableFloat4
{
    // ONNX QuantizeLinear-23+ and DequantizeLinear-23+ specify (x / scale) + zero
    // and (x - zero) * scale, respectively. A zero point is a typed tensor, not a flag.
    private void Quantization(OnnxExpression expr, NodeProto node, int source, int target)
    {
        bool encode = node.OpType == "QuantizeLinear";
        string data = node.Input[0], scale = node.Input[1], output = node.Output[0];
        string? zero = node.Input.Count > 2 && node.Input[2].Length > 0 ? node.Input[2] : null;
        if ((encode ? target : source) != Element || !Floating(encode ? source : target) ||
            zero != null && types.Resolve(zero) != Element) throw Unsupported();

        int scaleType = types.Resolve(scale);
        long precision = node.Attribute.FirstOrDefault(a => a.Name == "precision")?.I ?? 0;
        if (!Floating(scaleType) && scaleType != LowPrecision.ExponentOnly ||
            encode && (precision == 0 ? scaleType : precision) != 1) throw Unsupported();

        var geometry = Geometry(node, data, scale, zero);
        string x = encode ? ToFloat(expr, data, source) : Decode(expr, data);
        string factor = ToFloat(expr, scale, scaleType);
        // DQ uses output precision for the multiplication. Every FP4 difference
        // is exactly representable at half and bfloat16 precision.
        if (!encode && target != 1 && scaleType != target)
            factor = ToFloat(expr, expr.Cast(factor, target), target);
        string? center = zero == null ? null : Decode(expr, zero);
        geometry.Align(expr, ref x, ref factor, ref center);
        if (encode)
        {
            x = expr.Call("Div", [x, factor]);
            if (center != null) x = expr.Call("Add", [x, center]);
        }
        else
        {
            if (center != null) x = expr.Call("Sub", [x, center]);
            x = expr.Call("Mul", [x, factor]);
        }
        x = geometry.Restore(expr, x);
        if (encode) Encode(expr, x, output);
        else FloatingResult(expr, x, output, target);
    }

    private ScaleGeometry Geometry(NodeProto node, string data, string scale, string? zero)
    {
        long[]? shape = types.FixedDimensions(data) ?? types.Shape(data)?.Dim.Select(d =>
            d.ValueCase == Dimension.ValueOneofCase.DimValue ? d.DimValue : -1L).ToArray();
        long[] scales = types.FixedDimensions(scale) ?? throw Unsupported();
        long[]? centers = zero == null ? null : types.FixedDimensions(zero) ?? throw Unsupported();
        if (shape is { Length: > TensorLayout.MaxRank }) throw Invalid();
        _ = TensorLayout.Elements(scales);
        if (centers != null) _ = TensorLayout.Elements(centers);
        int? axis = ShapeInference.QuantizationAxis(node, shape, scales, centers);
        long block = node.Attribute.FirstOrDefault(a => a.Name == "block_size")?.I ?? 0;
        if (block > 0)
        {
            // Fixed shapes are required for blocking. Per-axis and per-tensor
            // operations may retain a symbolic batch and other independent axes.
            if (shape == null || shape.Length >= TensorLayout.MaxRank || shape.Any(n => n <= 0))
                throw Unsupported();
            _ = TensorLayout.Elements(shape);
        }
        return new(shape ?? [], scales, centers, axis, block);
    }

    private readonly record struct ScaleGeometry(long[] Shape, long[] Scales, long[]? Centers, int? Axis, long Block)
    {
        private bool FullBlocks => Axis is int axis && Block > 0 && Shape[axis] % Block == 0;

        internal void Align(OnnxExpression expr, ref string x, ref string scale, ref string? zero)
        {
            if (Axis is not int axis)
            {
                if (Scales.Length != 0) scale = expr.Call("Squeeze", [scale, expr.Vector(0)]);
                if (zero != null && Centers is [1]) zero = expr.Call("Squeeze", [zero, expr.Vector(0)]);
                return;
            }
            if (Block == 0 || FullBlocks)
            {
                // For complete blocks expose the within-block dimension of
                // the data. A broadcast scale stays compact even for large weights.
                if (FullBlocks)
                {
                    long[] blocked = [.. Shape.AsSpan(0, axis), Scales[axis], Block, .. Shape.AsSpan(axis + 1)];
                    x = expr.Call("Reshape", [x, expr.Vector(blocked)]);
                }
                else if (Shape.Length == 1) return;
                string axes = FullBlocks ? expr.Vector(axis + 1) :
                    expr.Vector(Enumerable.Range(0, Shape.Length).Where(i => i != axis).Select(i => (long)i).ToArray());
                scale = expr.Call("Unsqueeze", [scale, axes]);
                if (zero != null) zero = expr.Call("Unsqueeze", [zero, axes]);
                return;
            }

            // Tail blocks must stop at the input extent. Build only a bounded
            // vector of indices; neither a padded weight nor a repeated literal
            // proportional to the tensor size is serialized into the stage.
            string range = expr.Call("Range", [expr.Long(0), expr.Long(Shape[axis]), expr.Long(1)]);
            string indices = expr.Call("Div", [range, expr.Long(Block)]);
            var dimension = OnnxExpression.Integer("axis", axis);
            scale = expr.Call("Gather", [scale, indices], dimension);
            if (zero != null) zero = expr.Call("Gather", [zero, indices], dimension);
        }

        internal string Restore(OnnxExpression expr, string value) =>
            FullBlocks ? expr.Call("Reshape", [value, expr.Vector(Shape)]) : value;
    }
}
