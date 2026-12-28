using InfiniteGPU.Compute.Operators;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.Delegation;
using Region = InfiniteGPU.Runtime.TensorRegion;

internal sealed partial class PortableTensorTests
{
    private async Task CheckTilesAsync()
    {
        const int rows = 64, cols = 128, budget = 1 << 20;
        var bitmap = new TensorSpec(ScalarType.UInt8, [rows / 8, cols / 8, 8]);
        byte[] expectedMask = [.. Enumerable.Repeat(new byte[] { 0x33, 0xcc }, bitmap.Bytes / 2)
            .SelectMany(pair => pair)];
        foreach (var type in new[] { ScalarType.Float16, ScalarType.BFloat16 })
        foreach (bool absolute in new[] { false, true })
        {
            var input = new TensorSpec(type, [rows, cols]);
            var choose = absolute ? MatrixFunction.SparseAbsTile : MatrixFunction.SparseTile;
            var select = new Region([input], [.. Enumerable.Range(0, 5).Select(projection =>
                new RegionStep(new MatrixRoutine(choose, projection), [0]))], [1, 2, 3, 4, 5], budget);
            Check(!PhoneAcceleration.CanAccelerate(select));
            Check(select.Values[2].Type == ScalarType.Int16 &&
                select.Values[2].PhysicalPort().Dimensions.AsSpan().SequenceEqual([rows, 2L, cols / 32, 2]));
            Check(PortableRegionGraph.Header(select.Values[2]).AsSpan().IndexOf("|u1"u8) >= 0);

            // Distinct magnitudes 1..16 select the two diagonal 2x2 blocks of each
            // 4x4 tile. Build the expected rows directly, without invoking the selector.
            ushort[] words = new ushort[rows * cols], dense = new ushort[rows * cols];
            ushort[] packed = new ushort[words.Length / 2], transposed = new ushort[words.Length / 2];
            for (int r = 0; r < rows; r++)
            for (int c = 0; c < cols; c++)
            {
                float value = (absolute ? -1 : 1) * (1 + r % 4 * 4 + c % 4);
                ushort word = Narrow(type, value);
                words[r * cols + c] = word;
                bool selected = (r & 2) == (c & 2);
                dense[r * cols + c] = selected ? word : (ushort)(word & 0x8000);
                if (!selected) continue;
                packed[r * (cols / 2) + c / 4 * 2 + c % 2] = word;
                transposed[c * (rows / 2) + r / 4 * 2 + r % 2] = word;
            }
            byte[] data = Raw<ushort>(words);
            var result = await RoundTripAsync(select, [data]);
            Check(result.ObservedTarget.Provider == "ManagedCpu" &&
                result.Tensors[0].SequenceEqual(Raw<ushort>(packed)) &&
                result.Tensors[1].SequenceEqual(Metadata(rows, cols)) &&
                result.Tensors[2].SequenceEqual(Raw<ushort>(transposed)) &&
                result.Tensors[3].SequenceEqual(Metadata(cols, rows)) &&
                result.Tensors[4].SequenceEqual(expectedMask));
            var apply = new Region([input, bitmap],
                [new(new MatrixRoutine(MatrixFunction.ApplyTile), [0, 1]),
                 new(new MatrixRoutine(MatrixFunction.ApplyTile, 1), [0, 1]),
                 new(new MatrixRoutine(MatrixFunction.ApplyTileDense), [0, 1])], [2, 3, 4], budget);
            var applied = await RoundTripAsync(apply, [data, expectedMask]);
            Check(applied.Tensors[0].SequenceEqual(result.Tensors[0]) &&
                applied.Tensors[1].SequenceEqual(result.Tensors[2]) && applied.Tensors[2].SequenceEqual(Raw<ushort>(dense)));
            // Validate an FP16/BF16 intermediate as well as a terminal mask.
            var chain = new Region([input],
                [new(new MatrixRoutine(choose, 4), [0]),
                 new(new MatrixRoutine(MatrixFunction.ApplyTileDense), [0, 1]),
                 new(new MatrixRoutine(MatrixFunction.ApplyTile), [2, 1])], [3], budget);
            Check((await RoundTripAsync(chain, [data])).Tensors[0].SequenceEqual(result.Tensors[0]));
            byte[] corrupt = result.Tensors[1].ToArray();
            corrupt[^1] = 0;
            Reject(() => PhoneKernel.ValidateOutputs(select, [data],
                result with { Tensors = result.Tensors.SetItem(1, corrupt) }, default));
            Reject(() => new Region([select.Values[2]], [new(new TensorOperation(OperationKind.Identity), [0])], [1], budget));
            byte[] nonFinite = data.ToArray();
            BitConverter.TryWriteBytes(nonFinite.AsSpan(^2), type == ScalarType.Float16 ? (ushort)0xfc00 : (ushort)0xff80);
            Reject(() => PhoneKernel.ValidateInputs(apply, [nonFinite, expectedMask], default));
            var invalidMask = expectedMask.ToArray();
            invalidMask[^1] = 0;
            // Invalid masks are rejected in the kernel. Keep the service channel reserved
            // for valid calls because a malformed transaction terminates the binding.
            try { await PhoneKernel.ExecuteAsync(apply, [data, invalidMask], Cpu, null, ct); }
            catch (InvalidDataException) { continue; }
            throw new InvalidDataException("A malformed 2:4 mask reached a phone result.");
        }
        Report("PASS 2:4 phone channel FP16 and BF16 across 4 CUTLASS tile operators, " +
            "exact dense, packed, transposed, mask and Int16 metadata, checked intermediates and refusals.");

        static byte[] Metadata(int height, int width) =>
            [.. Enumerable.Range(0, height * width / 8).Select(i =>
                ((i / (width / 8)) & 8) == 0 ? (byte)0x44 : (byte)0xee)];
    }

    private static ushort Narrow(ScalarType type, float value)
    {
        if (type == ScalarType.Float16) return BitConverter.HalfToUInt16Bits((Half)value);
        uint bits = BitConverter.SingleToUInt32Bits(value);
        uint fraction = bits & 0xffff;
        uint top = bits >> 16;
        return (ushort)(top + (fraction > 0x8000 || fraction == 0x8000 && (top & 1) != 0 ? 1 : 0));
    }

    private async Task CheckPackedProductsAsync()
    {
        const int size = 64, budget = 1 << 20;
        foreach (var type in new[] { ScalarType.Float16, ScalarType.BFloat16 })
        foreach (bool packed in new[] { false, true })
        {
            var vector = new TensorSpec(type, [size]);
            int width = packed ? size / 2 : size;
            TensorSpec[] shapes = [new(type, [2, size]), new(ScalarType.UInt8, [size, width]), vector, vector];
            // Select only the first entry along K. Column zero has weight -1,
            // the others +1, for both signed four-bit and signed eight-bit codes.
            byte[] weight = [.. Enumerable.Repeat(packed ? (byte)0x99 : (byte)129, size * width)];
            weight[0] = packed ? (byte)0x97 : (byte)127;
            float Scale(int c) => 1 + c % 2;
            float Bias(int c) => c < 32 ? -.5f : .25f;
            byte[] Encode(int length, Func<int, float> value) =>
                Raw<ushort>(Enumerable.Range(0, length).Select(i => Narrow(type, value(i))).ToArray());
            byte[][] data = [Encode(2 * size, i => i == 0 ? 1 : i == size ? -1 : 0), weight,
                Encode(size, Scale), Encode(size, Bias)];
            foreach (var (function, bias) in new[]
            {
                (MatrixFunction.MixedProduct, false), (MatrixFunction.MixedProduct, true),
                (MatrixFunction.MixedProductRelu, true), (MatrixFunction.MixedProductSilu, true)
            })
            {
                var graph = new Region(shapes[..(bias ? 4 : 3)],
                    [new(new MatrixRoutine(function), bias ? [0, 1, 2, 3] : [0, 1, 2])], [bias ? 4 : 3], budget);
                Check(!PhoneAcceleration.CanAccelerate(graph));
                var expected = Encode(2 * size, i =>
                {
                    int c = i % size;
                    float x = (i < size ? 1 : -1) * (c == 0 ? -1 : 1) * Scale(c) + (bias ? Bias(c) : 0);
                    return function switch
                    {
                        MatrixFunction.MixedProductRelu => Math.Max(x, 0),
                        MatrixFunction.MixedProductSilu => x / (1 + MathF.Exp(-x)),
                        _ => x
                    };
                });
                var result = await RoundTripAsync(graph, data[..graph.InputCount]);
                Check(result.ObservedTarget.Provider == "ManagedCpu" && result.Tensors[0].SequenceEqual(expected));
                Check(graph.Values[^1].Type == type &&
                    graph.Values[^1].PhysicalPort().Dimensions.AsSpan().SequenceEqual([2L, size, 2]));
                byte[][] corrupted = data[..graph.InputCount];
                corrupted[^1] = Encode(size, i => i == size - 1 ? float.PositiveInfinity : 1);
                Reject(() => PhoneKernel.ValidateInputs(graph, corrupted, default));
            }
        }

        TensorSpec[] ports = [new(ScalarType.Float32, [1, 64]), new(ScalarType.Int32, [2, 8]),
            new(ScalarType.Float32, [2, 2]), new(ScalarType.Int8, [2, 2])];
        var product = new MatrixRoutine(MatrixFunction.WeightInt4Split) { Split = 32 };
        var split = new Region(ports, [new(product, [0, 1, 2, 3])], [4], budget);
        var row = new float[64];
        row[0] = 1;
        row[33] = 2;
        var packedCodes = new byte[64];
        packedCodes[0] = 0x23;
        packedCodes[16] = 0x75;
        packedCodes[32] = 0xa8;
        packedCodes[48] = 0x54;
        var factors = Raw<float>([.5f, 3, 2, .25f]);
        var values = await RoundTripAsync(split, [Raw<float>(row), packedCodes, factors, [254, 1, 3, 253]]);
        Check(values.ObservedTarget.Provider == "ManagedCpu" &&
            values.Tensors[0].SequenceEqual(Raw<float>([18.5f, 25f])));
        Reject(() => new Region(ports, [new(new TensorBitCast(ScalarType.Int32), [1]),
            new(product, [0, 4, 2, 3])], [5], budget));
        Report("PASS 16 physical mixed matrix contracts, signed 4/8-bit weights, FP16/BF16 scales and biases, " +
            "ReLU, SiLU and split Int4 zero points over the phone channel.");
    }
}
