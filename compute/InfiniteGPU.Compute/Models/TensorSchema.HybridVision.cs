using System.Text.Json;
using InfiniteGPU.Compute.Planning;

namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private HybridVisionGeometry BindHybridVision(JsonElement root, string prefix = "model.")
    {
        var shape = HybridVisionGeometry.Read(root);
        var tower = prefix + "vision_tower.";
        var stack = BindHybrid(root.GetProperty("vision_config"), tower);
        Matrix(tower + "patchifier.weight", stack.Width, shape.PatchWidth);
        if (Has(tower + "patchifier.bias")) throw new NotSupportedException(TensorProgram.Unknown);
        var projector = prefix + "multi_modal_projector.";
        Vector(projector + "layer_norm.weight", stack.Width);
        Vector(projector + "layer_norm.bias", stack.Width);
        Linear("linear_1", shape.ProjectorHiddenSize, shape.MergedWidth);
        Linear("linear_2", shape.TextWidth, shape.ProjectorHiddenSize);
        return shape with { Encoder = stack };

        void Linear(string layer, int output, int input)
        {
            Matrix(projector + layer + ".weight", output, input);
            string bias = projector + layer + ".bias";
            if (shape.Bias) Vector(bias, output);
            else if (Has(bias)) throw new NotSupportedException(TensorProgram.Incomplete);
        }
    }
}
