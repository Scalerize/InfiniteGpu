namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    // A table lookup or a fully masked modality may still have the shape of
    // a projection. Register only matrices used by a linear operator at runtime.
    private void VideoMatrix(string name, int output, int input, bool active = true)
    {
        Matrix(name, output, input);
        if (active) _declaredVideoProjections?.Remove(name);
    }

    private void VideoLinear(string path, int output, int input, bool active = true)
    {
        VideoMatrix(path + ".weight", output, input, active);
        Vector(path + ".bias", output);
    }

    private void BiasFreeVideoLinear(string path, int rows, int columns)
    {
        VideoMatrix(path + ".weight", rows, columns);
        if (Has(path + ".bias")) throw new NotSupportedException("A bias-free projection has an unexpected bias.");
    }

    private void VideoNorm(string path, int size)
    {
        Vector(path + ".weight", size);
        Vector(path + ".bias", size);
    }

    private void VideoFilter(string path, int output, int input, int kernel, int rank = 5)
    {
        var shape = Shape(path + ".weight", rank);
        if (shape[0] != output || shape[1] != input || shape.Skip(2).Any(d => d != kernel))
            throw new NotSupportedException(TensorProgram.Incomplete);
        Vector(path + ".bias", output);
    }

    private (int[] Widths, int Residuals) BindVideoDecoder(int channels, string shortcut, string upsample,
        int upsampleRank, string outputNorm, Action<string, int> norm)
    {
        const string decoder = "vae.decoder.";
        const string stages = decoder + "up_blocks.";
        int levels = Count(stages, ".resnets.0.conv1.conv.weight");
        int residuals = Count(stages + "0.resnets.", ".conv1.conv.weight");
        if (levels is < 3 or > 12 || residuals < 1 || Count(decoder + "mid_block.resnets.", ".conv1.conv.weight") != 2)
            throw new NotSupportedException("Unsupported video decoder depth.");
        int[] widths = new int[levels];
        int width = (int)Shape(decoder + "conv_in.conv.weight", 5)[0];
        VideoFilter(decoder + "conv_in.conv", width, channels, 3);
        for (int i = 0; i < 2; ++i) Residual($"{decoder}mid_block.resnets.{i}.", width, width);
        for (int i = 0; i < levels; ++i)
        {
            string stage = $"{stages}{i}.";
            int next = (int)Shape(stage + "resnets.0.conv1.conv.weight", 5)[0];
            if (i == 0 && next != width || Count(stage + "resnets.", ".conv1.conv.weight") != residuals)
                throw new NotSupportedException(TensorProgram.Incomplete);
            for (int n = 0; n < residuals; ++n)
            {
                Residual($"{stage}resnets.{n}.", width, next);
                width = next;
            }
            widths[i] = width;
            string filter = stage + "upsamplers.0." + upsample;
            if (i < levels - 1) VideoFilter(filter, width, width, 3, upsampleRank);
            else if (Has(filter + ".weight")) throw new NotSupportedException(TensorProgram.Incomplete);
        }
        norm(decoder + outputNorm, width);
        VideoFilter(decoder + "conv_out.conv", 3, width, 3);
        return (widths, residuals);

        void Residual(string path, int input, int output)
        {
            norm(path + "norm1", input);
            VideoFilter(path + "conv1.conv", output, input, 3);
            norm(path + "norm2", output);
            VideoFilter(path + "conv2.conv", output, output, 3);
            if (input != output) VideoFilter(path + shortcut, output, input, 1);
            else if (Has(path + shortcut + ".weight")) throw new NotSupportedException(TensorProgram.Incomplete);
        }
    }
}
