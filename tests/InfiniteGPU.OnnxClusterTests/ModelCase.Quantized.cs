using Google.Protobuf;
using InfiniteGPU.PartitionTests;
using Onnx;

namespace InfiniteGPU.OnnxClusterTests;

internal sealed partial record ModelCase
{
    internal const string ExtendedProjection = "quantized-packed-cpu";
    internal static bool IsQuantized(string name) => name is "quantized" or "quantized-packed" or ExtendedProjection;

    // One quantized input projection, its fused nonlinearity and a dense
    // output projection. Both the shared bias and the first weight table
    // have seven rows, just like the varying input, for three shards 2/2/3.
    internal static ModelCase Quantized(string name)
    {
        const int rows = 7, length = 4, n = 7, output = 32, block = 16;
        // Changing K alone makes either the dense or packed weight the largest
        // static operand. The planner still chooses which operator to divide.
        int k = name == "quantized" ? 64 : 512;
        var model = Graphs.Model(name);
        model.OpsetImport.Add(new OperatorSetIdProto { Domain = "com.microsoft", Version = 1 });
        var g = model.Graph;
        g.Input.Add(Graphs.Tensor("x", 1, "batch", length, k));
        g.Input.Add(Graphs.Tensor("bias", 1, n));
        g.Output.Add(Graphs.Tensor("scores", 1, "batch", length, output));
        var input = Enumerable.Range(0, rows * length * k)
            .Select(i => ((i * 37 + i / 23) % 29 - 14) / 32f).ToArray();
        var bias = Enumerable.Range(0, n).Select(i => (i - 3) / 32f).ToArray();
        var projection = Enumerable.Range(0, n * output).Select(i => (i * 7 % 23 - 11) / 32f).ToArray();
        var packed = new byte[n * k / 2];
        var scales = new float[n * (k / block)];
        for (int channel = 0; channel < n; ++channel)
        {
            for (int x = 0; x < k; x += 2)
                packed[(channel * k + x) / 2] = (byte)(Q(channel, x) | Q(channel, x + 1) << 4);
            for (int j = 0; j < k / block; ++j) scales[channel * (k / block) + j] = Scale(channel, j);
        }
        g.Initializer.Add(new TensorProto { Name = "packed", DataType = 2,
            Dims = { n, k / block, block / 2 }, RawData = ByteString.CopyFrom(packed) });
        g.Initializer.Add(new TensorProto { Name = "scales", DataType = 1,
            Dims = { n * (k / block) }, FloatData = { scales } });
        g.Initializer.Add(new TensorProto { Name = "projection", DataType = 1,
            Dims = { n, output }, FloatData = { projection } });
        var low = Graphs.Op("MatMulNBits", ["x", "packed", "scales"], "low");
        low.Domain = "com.microsoft";
        foreach (var (key, value) in new[] { ("K", k), ("N", n), ("bits", 4), ("block_size", block), ("accuracy_level", 1) })
            low.Attribute.Add(new AttributeProto { Name = key, Type = AttributeProto.Types.AttributeType.Int, I = value });
        var hidden = Graphs.Op("BiasGelu", ["low", "bias"], "hidden");
        hidden.Domain = "com.microsoft";
        g.Node.Add([low, hidden, Graphs.Op("MatMul", ["hidden", "projection"], "scores")]);

        var data = Build(name, model.ToByteArray(),
            [Input("x", input, rows, length, k), Input("bias", bias, n)], 3, checkStages: false);
        var expected = new float[rows * length * output];
        for (int i = 0; i < rows * length; ++i)
        {
            for (int channel = 0; channel < n; ++channel)
            {
                double activation = bias[channel];
                // Use the uncompressed coefficients. The oracle never decodes
                // an ONNX buffer or calls an ORT kernel.
                for (int j = 0; j < k; ++j)
                    activation += input[i * k + j] * (Q(channel, j) - 8) * Scale(channel, j / block);
                double value = Gelu(activation);
                for (int j = 0; j < output; ++j)
                    expected[i * output + j] += (float)(value * projection[channel * output + j]);
            }
        }
        var actual = (float[])data.Expected["scores"].Values;
        if (expected.Length != actual.Length || expected.All(x => x == expected[0]))
            throw new InvalidDataException("Invalid quantized reference.");
        var error = expected.Zip(actual, (a, b) => Math.Abs(a - b)).Max();
        if (!(error <= 1e-6f)) throw new InvalidDataException("Quantized reference disagrees with ONNX Runtime.");
        Console.WriteLine($"Verified four-bit reference, rows={rows}, channels={n}, width={output}, error={error:G6}.");
        if (name == ExtendedProjection)
        {
            // MatMul-13 and the two Microsoft v1 kernels are unchanged.
            // Use the independent analytic result for the opset 26 upload.
            model.OpsetImport.Single(i => i.Domain.Length == 0).Version = 26;
            data = data with { Model = model.ToByteArray() };
        }
        return data with { Expected = new Dictionary<string, Reference> { ["scores"] = new([rows, length, output], expected) } };

        static int Q(int i, int j) => (13 * i + 7 * j + j / 3) % 16;
        float Scale(int i, int j) => (1 + (i + j) % 2) / (8f * k);
    }

    private static double Gelu(double x)
    {
        // The dyadic fixture coefficients guarantee |x| < 1. Evaluate erf
        // through its absolutely convergent Taylor series on that interval.
        if (Math.Abs(x) >= 1) throw new InvalidDataException("Unexpected activation.");
        double t = x / Math.Sqrt(2), term = t, sum = t;
        for (int i = 1; i < 16; ++i)
        {
            term *= -t * t / i;
            sum += term / (2 * i + 1);
        }
        return x * (.5 + sum / Math.Sqrt(Math.PI));
    }
}
