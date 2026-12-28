using System.Numerics;
using Google.Protobuf;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.Formats.Onnx;
using Microsoft.ML.OnnxRuntime;
using Onnx;
using Xunit;
using static InfiniteGPU.PartitionTests.Graphs;

namespace InfiniteGPU.PartitionTests;

public sealed class SpectralPrecisionTests
{
    private const int Rows = 5, Budget = 1 << 20;
    private static double Phase(int sample, int frequency, int n) => 2 * Math.PI * sample * frequency / n;
    private static float Datum(int row, int i) => (float)(Math.Sin(i + 3 * row) - Math.Cos(i / 2d + row));

    [Theory]
    [InlineData(17, 7, 7)]
    [InlineData(18, 8, 8)]
    [InlineData(19, 9, 6)]
    [InlineData(20, 7, 11)]
    [InlineData(22, 8, 5)]
    [InlineData(24, 9, 9)]
    public void OneSidedInverseRecoversEvenOddAndResizedSignals(int version, int sourceLength, int length)
    {
        int bins = sourceLength / 2 + 1;
        var model = Model("inverse");
        model.OpsetImport[0].Version = version;
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, "batch", bins, 2));
        g.Initializer.Add(new TensorProto { Name = "length", DataType = 6, Int32Data = { length } });
        var op = Op("DFT", ["x", "length"], "y");
        if (version < 20) op.Attribute.Add(OnnxExpression.Integer("axis", 1));
        else
        {
            g.Initializer.Add(new TensorProto { Name = "axis", DataType = 7, Int64Data = { -2 } });
            op.Input.Add("axis");
        }
        op.Attribute.Add(OnnxExpression.Integer("onesided", 1));
        op.Attribute.Add(OnnxExpression.Integer("inverse", 1));
        g.Node.Add(op);
        g.Output.Add(Tensor("y", 1, "batch", length, 1));
        float[] spectrum = new float[Rows * bins * 2];
        for (int b = 0; b < Rows; ++b)
        for (int k = 0; k < bins; ++k)
        {
            Complex value = 0;
            for (int j = 0; j < sourceLength; j++)
                value += Datum(b, j) * Complex.FromPolarCoordinates(1, -Phase(k, j, sourceLength));
            spectrum[(b * bins + k) * 2] = (float)value.Real;
            spectrum[(b * bins + k) * 2 + 1] = (float)value.Imaginary;
        }
        var result = Execute(model, [Input("x", spectrum, Rows, bins, 2)]);
        Assert.Equal([Rows, length, 1], result.Dimensions.ToArray());
        for (int b = 0; b < Rows; b++)
        for (int i = 0; i < length; i++)
        {
            // Complete the missing half explicitly, independently of the
            // worker implementation. Inverse DFT then discards the imaginary part.
            Complex y = 0;
            for (int k = 0; k < length; k++)
            {
                int f = Math.Min(k, length - k);
                if (f >= bins) continue;
                int index = (b * bins + f) * 2;
                Complex x = new(spectrum[index], spectrum[index + 1]);
                if (f != k) x = Complex.Conjugate(x);
                y += x * Complex.FromPolarCoordinates(1, Phase(i, k, length));
            }
            Assert.InRange(Math.Abs(y.Real / length - result[b, i, 0]), 0, 3e-6);
            if (sourceLength == length)
                Assert.InRange(Math.Abs(Datum(b, i) - result[b, i, 0]), 0, 3e-6);
        }
    }

    [Theory]
    [InlineData(17, 1)]
    [InlineData(19, 2)]
    [InlineData(20, 1)]
    [InlineData(24, 2)]
    public void ARealWindowAppliesToBothSignalComponents(int version, int components)
    {
        const int Samples = 19, Width = 7, Hop = 4;
        var model = Model("window");
        model.OpsetImport[0].Version = version;
        var g = model.Graph;
        g.Input.Add(Tensor("x", 1, "batch", Samples, components));
        float[] window = Enumerable.Range(1, Width).Select(i => i / 9f).ToArray();
        g.Initializer.Add(new TensorProto { Name = "step", DataType = 7, Int64Data = { Hop } });
        g.Initializer.Add(new TensorProto { Name = "window", DataType = 1, Dims = { Width }, FloatData = { window } });
        var op = Op("STFT", ["x", "step", "window"], "y");
        op.Attribute.Add(OnnxExpression.Integer("onesided", 0));
        g.Node.Add(op);
        int frames = (Samples - Width) / Hop + 1;
        g.Output.Add(Tensor("y", 1, "batch", frames, Width, 2));
        float[] data = Enumerable.Range(0, Rows * Samples * components)
            .Select(i => Datum(i / components / Samples, i % (Samples * components))).ToArray();
        var result = Execute(model, [Input("x", data, Rows, Samples, components)]);
        Assert.Equal([Rows, frames, Width, 2], result.Dimensions.ToArray());
        for (int b = 0; b < Rows; b++)
        for (int f = 0; f < frames; f++)
        for (int k = 0; k < Width; k++)
        {
            Complex y = 0;
            for (int j = 0; j < Width; j++)
            {
                int index = (b * Samples + f * Hop + j) * components;
                var value = new Complex(data[index], components == 1 ? 0 : data[index + 1]);
                y += window[j] * value * Complex.FromPolarCoordinates(1, -Phase(j, k, Width));
            }
            Assert.InRange(Math.Abs(y.Real - result[b, f, k, 0]), 0, 3e-6);
            Assert.InRange(Math.Abs(y.Imaginary - result[b, f, k, 1]), 0, 3e-6);
        }
    }

    private static Microsoft.ML.OnnxRuntime.Tensors.Tensor<float> Execute(ModelProto model, NamedOnnxValue[] data)
    {
        byte[] source = model.ToByteArray();
        var admission = new ExecutionAdmission(source, Budget, Budget, default);
        long peak = admission.Verify(data, default);
        Assert.Throws<InsufficientMemoryException>(() =>
            new ExecutionAdmission(source, peak - 1, Budget, default).Verify(data, default));
        Assert.Equal(source, model.ToByteArray());
        var lowered = ModelProto.Parser.ParseFrom(admission.Executable);
        Assert.Same(lowered, PortableKernels.Lower(lowered, default));
        var output = Inference.Run(admission.Executable, data)["y"];
        admission.VerifyOutputs([InferenceTensors.Copy(output, Budget)]);
        var plan = Compiler.Compile(source, data, Budget, 2, microBatchCount: 2);
        Assert.Equal(2, plan.Count);
        for (int i = 0; i < 2; i++)
            Inference.Compare(admission.Executable, plan, InferenceTensors.Slice(data, i, 2).ToArray());
        return output.AsTensor<float>();
    }
}
