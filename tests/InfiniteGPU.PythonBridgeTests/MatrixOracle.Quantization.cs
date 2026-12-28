using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class MatrixOracle
{
    internal const int QuantizedCount = 56;
    internal const int QuantizedWrites = 22;
    internal const int ObserverStateWrites = 2;

    private static bool IsLowBit(LibrarySchema schema) => schema.Name is "_weight_int8pack_mm" or
        "_convert_weight_to_int4pack_for_cpu" or "_weight_int4pack_mm_for_cpu";

    internal static bool IncludesQuantized(LibrarySchema schema) =>
        AtenOperations.IsAffineSimulation(schema) || IsLowBit(schema) ||
            schema.Name == "_fused_moving_avg_obs_fq_helper_functional" || AtenOperations.IsPrivateObserver(schema) ||
            AtenOperations.IsQuantizedTensor(schema) || AtenOperations.IsAffineList(schema);

    private static bool SeedWithOperation(LibrarySchema pure) =>
        AtenOperations.IsAffineList(pure) || AtenOperations.IsQuantizedTensor(pure) &&
        pure.Name is not ("q_per_channel_scales" or "q_per_channel_zero_points");

    private static Sample Example(LibrarySchema pure) =>
        AtenOperations.IsSparseIndex(pure) ? SparseIndexExample(pure) :
        IncludesQuantized(pure) ? Quantized(pure) :
        AtenOperations.Kind(pure) == OperationKind.Fourier ? Fourier(pure) : Matrix(pure);

    private static Sample Quantized(LibrarySchema schema)
    {
        if (AtenOperations.IsQuantizedTensor(schema) || AtenOperations.IsAffineList(schema)) return Encoded(schema);
        if (schema.Name == "_fused_moving_avg_obs_fq_helper_functional")
            return new([F([2, 3], -2, -1, .25f, .75f, 2, 5), I([1], 1), I([1], 1),
                    F([1], 0), F([1], 0), F([1], 1), I([1], 0)],
                new(new AtenNumber("averaging_const", .5), new AtenInteger("quant_min", 0), new AtenInteger("quant_max", 7),
                    new AtenInteger("ch_axis", 0), new AtenFlag("per_row_fake_quant", false), new AtenFlag("symmetric_quant", false)),
                [F([2, 3], -1, -1, 0, 1, 2, 2.5f), new(FxElementType.Bool, [2, 3], [0, 1, 1, 1, 1, 0]),
                    F([1], -1), F([1], 2.5f), F([1], .5f), I([1], 2)]);
        if (schema.Name is "_convert_weight_to_int4pack_for_cpu" or "_weight_int4pack_mm_for_cpu")
            return FourBitSample(schema.Name == "_convert_weight_to_int4pack_for_cpu");
        if (schema.Name == "_weight_int8pack_mm")
        {
            // Alternating signs in both matrix rows. Exercise the signed SIMD path.
            var x = Enumerable.Range(0, 64).Select(k => k < 32 ? 1f : k % 2 == 0 ? 2f : -2f).ToArray();
            var weights = Enumerable.Range(0, 512).Select(k =>
                unchecked((byte)(k % 2 == 0 ? k / 32 + 1 : -2))).ToArray();
            var scales = Enumerable.Range(1, 16).Select(n => n / 16f).ToArray();
            var expected = Enumerable.Range(0, 32).Select(n => n < 16 ? (n - 1f) * (n + 1) :
                2f * (n - 16 + 3) * (n - 16 + 1)).ToArray();
            return new([F([2, 32], x), new(FxElementType.Int8, [16, 32], weights), F([16], scales)],
                new(), [F([2, 16], expected)]);
        }
        bool learnable = schema.Name.Contains("_learnable_", StringComparison.Ordinal);
        bool enabled = schema.Name == "_fake_quantize_per_tensor_affine_cachemask_tensor_qparams";
        bool channel = schema.Name.Contains("_per_channel_", StringComparison.Ordinal);
        bool gradient = schema.Name.EndsWith("_backward", StringComparison.Ordinal);
        var attributes = new List<AtenArgument> { new AtenInteger("quant_min", -2), new AtenInteger("quant_max", 2) };
        if (channel) attributes.Add(new AtenInteger("axis", 1));
        if (learnable) attributes.Add(new AtenNumber("grad_factor", .5));
        var inputs = new List<FxTensor>();
        if (gradient) inputs.Add(F([2, 2], 1, 1, 1, 1));
        inputs.Add(F([2, 2], -4, .3f, 1.1f, 5));
        if (schema.Name == "fake_quantize_per_tensor_affine_cachemask")
        {
            attributes.Add(new AtenNumber("scale", 1));
            attributes.Add(new AtenInteger("zero_point", 0));
        }
        else
        {
            inputs.Add(channel ? F([2], 1, .5f) : F([1], 1));
            inputs.Add(learnable ? channel ? F([2], 0, 0) : F([1], 0) :
                channel ? I([2], 0, 0) : I([1], 0));
            if (enabled) inputs.Add(I([1], 1));
        }
        FxTensor[] expectedValues;
        if (gradient)
            expectedValues = [F([2, 2], 0, 1, 1, 0), channel ? F([2], -1.05f, 1.2f) : F([1], -.2f),
                channel ? F([2], -.5f, -.25f) : F([1], -1)];
        else
        {
            var value = channel ? F([2, 2], -2, .5f, 1, 1) : F([2, 2], -2, 0, 1, 2);
            expectedValues = schema.Outputs.Length == 1 ? [value] :
                [value, new(FxElementType.Bool, [2, 2], [0, 1, 1, 0])];
        }
        return new([.. inputs], new([.. attributes]), expectedValues);
    }
}
