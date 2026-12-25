namespace InfiniteGPU.Compute.Models;

public sealed partial class TensorSchema
{
    private void TemporalResidual(string root, int width, int kernel)
    {
        string group = root + "group_tdnn_block.";
        TemporalUnit(group + "0", width, width, 1);
        int part = (int)Shape(group + "1.weight", 3)[1];
        if (width % part != 0) throw new NotSupportedException(TensorProgram.Incomplete);
        TemporalConvolution(group + "1", width, part, kernel);
        TemporalNorm(group + "3", width);
        TemporalUnit(group + "4", width, width, 1);
        string gate = root + "se_layer.se_layer.";
        int squeeze = (int)Shape(gate + "0.weight", 3)[0];
        TemporalConvolution(gate + "0", squeeze, width, 1);
        TemporalNorm(gate + "2", squeeze);
        TemporalConvolution(gate + "3", width, squeeze, 1);
    }

    private void TemporalConvolution(string path, int output, int input, int kernel)
    {
        if (!Shape(path + ".weight", 3).AsSpan().SequenceEqual([(long)output, input, kernel]))
            throw new NotSupportedException(TensorProgram.Incomplete);
        if (Has(path + ".bias")) Vector(path + ".bias", output);
    }

    private void TemporalUnit(string path, int output, int input, int kernel)
    {
        TemporalConvolution(path + ".conv_layer", output, input, kernel);
        TemporalNorm(path + ".bn", output);
    }

    private void TemporalNorm(string path, int width)
    {
        Vector(path + ".running_mean", width);
        Vector(path + ".running_var", width);
        if (Has(path + ".weight")) Vector(path + ".weight", width);
        if (Has(path + ".bias")) Vector(path + ".bias", width);
    }
}
