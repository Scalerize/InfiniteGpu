using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Text.Json;
using InfiniteGPU.Compute.Models;

/// <summary>In-memory model-independent GGML benchmark. Every timed variant is validated first.</summary>
internal static partial class GgmlBench
{
    internal static void Run(int rows, int columns, int repeats)
    {
        if (rows < 8 || rows % 8 != 0 || columns < 256 || columns % 256 != 0 || repeats < 3)
            throw new ArgumentException("Expected rows divisible by 8, columns by 256 and at least three repeats.");
        var random = new Random(294);
        var input = Enumerable.Range(0, columns).Select(_ => random.NextSingle() - .5f).ToArray();
        var reference = new float[checked(rows * columns)];
        var decoded = new float[reference.Length];
        var product = new float[rows];
        var expected = new float[rows];
        foreach (var type in Enum.GetValues<GgmlType>().Where(GgmlVector.Supports))
        {
            var block = GgmlBlock.For(type);
            var packed = new byte[checked(rows * (int)block.RowBytes(columns))];
            random.NextBytes(packed);
            for (int i = 0; i < packed.Length; i += block.Bytes)
                Initialize(type, packed.AsSpan(i, block.Bytes), random);

            GgmlQuantization.Unpack(type, packed, reference);
            GgmlVector.Unpack(type, packed, decoded);
            if (!decoded.AsSpan().SequenceEqual(reference))
                throw new ArithmeticException($"Invalid SIMD unpacking for {type}.");
            for (int i = 0; i < rows; ++i)
            {
                double sum = 0;
                for (int k = 0; k < columns; k++) sum += (double)reference[i * columns + k] * input[k];
                expected[i] = (float)sum;
            }
            GgmlVector.Multiply(type, packed, input, product);
            double directError = Relative(product, expected);
            var variants = new List<Action>
            {
                () => GgmlQuantization.Unpack(type, packed, decoded),
                () => GgmlVector.Unpack(type, packed, decoded),
                () => { GgmlQuantization.Unpack(type, packed, decoded); Dot(decoded, input, product); },
                () => GgmlVector.Multiply(type, packed, input, product)
            };
            var layout = new GgmlTableLayout(type, rows, columns);
            byte[]? workspace = null;
            double? planeError = null;
            if (GgmlTableLayout.Supports(type) && rows % GgmlTableLayout.Lanes == 0)
            {
                workspace = new byte[layout.Bytes];
                var plane = new GgmlTable(layout, workspace);
                plane.Pack(packed);
                plane.Project(input, product);
                planeError = Relative(product, expected);
                variants.Add(() => new GgmlTable(layout, workspace).Project(input, product));
                variants.Add(() => new GgmlTable(layout, workspace).Pack(packed));
            }
            double[] times = MedianMilliseconds(variants, repeats);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                type = type.ToString(), rows, columns, repeats, wide = Vector512.IsHardwareAccelerated,
                packedBytes = packed.Length, directError, planeError,
                scalarUnpackMs = times[0], vectorUnpackMs = times[1], scalarDotMs = times[2], directMs = times[3],
                planeMs = workspace == null ? (double?)null : times[4],
                packingMs = workspace == null ? (double?)null : times[5], planeBytes = workspace?.Length
            }));
        }
    }

    internal static double Relative(float[] actual, float[] expected)
    {
        double error = 0, magnitude = 0;
        for (int i = 0; i < actual.Length; i++)
        {
            double difference = actual[i] - expected[i];
            error += difference * difference;
            magnitude += (double)expected[i] * expected[i];
        }
        double relative = Math.Sqrt(error / magnitude);
        if (!double.IsFinite(relative) || relative > 1e-5) throw new ArithmeticException($"Relative error {relative}.");
        return relative;
    }

    private static void Dot(float[] weight, float[] input, float[] output)
    {
        for (int i = 0; i < output.Length; i++)
        {
            var sum = Vector<float>.Zero;
            for (int k = 0; k < input.Length; k += Vector<float>.Count)
                sum += new Vector<float>(weight, i * input.Length + k) * new Vector<float>(input, k);
            output[i] = Vector.Sum(sum);
        }
    }

    internal static double[][] SampleMilliseconds(List<Action> variants, int repeats, int warmups,
        Action? beforeMeasurements = null)
    {
        var times = variants.Select(_ => new double[repeats]).ToArray();
        for (int trial = -warmups; trial < repeats; trial++)
        for (int k = 0; k < variants.Count; k++)
        {
            int index = (trial + warmups + k) % variants.Count;
            if (trial == 0 && k == 0) beforeMeasurements?.Invoke();
            long time = Stopwatch.GetTimestamp();
            variants[index]();
            if (trial >= 0) times[index][trial] = Stopwatch.GetElapsedTime(time).TotalMilliseconds;
        }
        return times;
    }

    internal static double[] MedianMilliseconds(List<Action> variants, int repeats)
    {
        return SampleMilliseconds(variants, repeats, 2).Select(values =>
        {
            Array.Sort(values);
            return (values[(repeats - 1) / 2] + values[repeats / 2]) * .5;
        }).ToArray();
    }

    private static void Initialize(GgmlType type, Span<byte> block, Random random)
    {
        if (type == GgmlType.MxFp4) { block[0] = (byte)random.Next(117, 125); return; }
        if (type == GgmlType.NvFp4)
        {
            for (int i = 0; i < 4; i++) block[i] = (byte)random.Next(1, 49);
            return;
        }
        float d = random.Next(1, 16) / 8192f;
        if (type == GgmlType.Q8_K) { BinaryPrimitives.WriteSingleLittleEndian(block, d); return; }
        int start = type switch { GgmlType.Q2_K => 80, GgmlType.Q3_K => 108, GgmlType.Q6_K => 208, _ => 0 };
        BinaryPrimitives.WriteUInt16LittleEndian(block[start..], BitConverter.HalfToUInt16Bits((Half)d));
        if (type is GgmlType.Q2_K or GgmlType.Q4_K or GgmlType.Q5_K or GgmlType.Q4_1 or GgmlType.Q5_1 or GgmlType.Q8_1)
            BinaryPrimitives.WriteUInt16LittleEndian(block[(start + 2)..], BitConverter.HalfToUInt16Bits((Half)(d * 4)));
    }
}
