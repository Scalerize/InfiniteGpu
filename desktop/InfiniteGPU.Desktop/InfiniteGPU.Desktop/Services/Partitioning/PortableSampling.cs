using System;
using System.Collections.Generic;
using InfiniteGPU.Contracts.Models;
using InfiniteGPU.Desktop.Services.Inference;
using Onnx;

namespace InfiniteGPU.Desktop.Services.Partitioning;

internal static class PortableSampling
{
    /// <summary>For probability p use P(U &lt; p) = p. Preserve the seed and draw once
    /// per input, including p=0 and p=1. The random step remains visible to planning.</summary>
    internal static bool Bernoulli(NodeProto op, KernelTypes types, GraphNames names, List<NodeProto> nodes)
    {
        int input = types.Resolve(op.Input[0]);
        if (input is not (1 or 10 or 11 or 16)) return false;
        int target = input;
        AttributeProto? seed = null;
        foreach (var attribute in op.Attribute)
        {
            switch (attribute)
            {
                case { Name: "dtype", Type: AttributeProto.Types.AttributeType.Int, HasI: true }:
                    target = checked((int)attribute.I);
                    if (!KernelProfileDto.CanTransfer(target)) throw OnnxFields.Malformed();
                    break;
                case { Name: "seed", Type: AttributeProto.Types.AttributeType.Float, HasF: true } when float.IsFinite(attribute.F):
                    seed = attribute;
                    break;
                default: throw OnnxFields.Malformed();
            }
        }

        int precision = input == 11 ? 11 : 1;
        var expr = new OnnxExpression(op.Domain, names, nodes);
        string probability = precision == input ? op.Input[0] : expr.Cast(op.Input[0], precision);
        var dtype = OnnxExpression.Integer("dtype", precision);
        string random = expr.Call("RandomUniformLike", [probability], seed == null ? [dtype] : [dtype, seed.Clone()]);
        if (target == 9) expr.Assign(op.Output[0], "Less", [random, probability]);
        else expr.Assign(op.Output[0], "Cast", [expr.Call("Less", [random, probability])], OnnxExpression.Integer("to", target));
        return true;
    }
}
