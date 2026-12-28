using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class DenseAttentionOracle
{
    internal const int Destinations = 2;
    private const int Budget = 1 << 20;
    private sealed record Example(FxTensor[] Inputs, AtenArguments Options, FxTensor[] Expected);

    internal static bool Includes(LibrarySchema schema) => AtenOperations.DenseAttentionArity(schema.Name) != 0 ||
        schema.Name is "_triton_multi_head_attention" or "_triton_scaled_dot_attention";

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        if (schema.Name.StartsWith("_triton_", StringComparison.Ordinal))
        {
            TensorOracle.Exercise(runtime, schema, [Triton(schema.Name)]);
            return;
        }

        Example example = Sample(schema.Name);
        var call = new FxAtenCall(schema.Name, "", [.. Enumerable.Range(0, example.Inputs.Length)], example.Options);
        var steps = Enumerable.Range(0, example.Expected.Length)
            .Select(port => new FxStep(FxOp.Aten, 0, Call: call with { Output = port })).ToArray();
        var region = new FxRegion(0, example.Inputs.Length, steps,
            [.. Enumerable.Range(example.Inputs.Length, steps.Length)]);
        var binding = FxBinding.ForExecution(region, example.Inputs, Budget, false, default);
        binding.Program.ValidateReachability();
        if (binding.Program.Steps.Any(s => !ReferenceEquals(s.Contract?.Schema, schema)) ||
            binding.Program.Steps[0].Operation is AttentionResult &&
            !Enumerable.Range(1, steps.Length - 1).All(binding.Program.SharesAttentionResult))
            throw new InvalidDataException("Attention projections were not fused under their source contract.");
        var actual = new FxRegionExecutor(runtime, default, Budget).Execute(region, example.Inputs, default);
        Verify(example.Expected, actual);
    }

    private static FxTensor Data(int[] shape, float[] values) =>
        new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(values.AsSpan()).ToArray());

    private static TensorCase Triton(string name)
    {
        if (name == "_triton_multi_head_attention")
        {
            var x = Data([1, 2, 2], [1, 2, 3, 4]);
            return new([x, Data([6, 2], [0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 1]),
                Data([6], [0, 0, 0, 0, 0, 0]), Data([2, 2], [1, 0, 0, 1]), Data([2], [1, -1])],
                new(new AtenInteger("embed_dim", 2), new AtenInteger("num_head", 2)), [3, 2, 3, 2]);
        }

        // _transform_bias_rescale_qkv has already scaled q when it enters Triton.
        float p = 1 / (1 + MathF.Exp(-1));
        return new([Data([1, 1, 1, 2], [1, 0]), Data([1, 1, 2, 2], [1, 0, 0, 1]),
            Data([1, 1, 2, 2], [2, 0, 4, 2])], new(), [4 - 2 * p, 2 - 2 * p]) { NormalizedFilter = true };
    }

    // Two unequal heads and two keys give a closed-form logistic probability.
    // The full 32-row block exercises the efficient kernel's row alignment.
    private static Example Sample(string name)
    {
        bool backward = name.EndsWith("_backward", StringComparison.Ordinal);
        bool ordered = name is "_flash_attention_forward" or "_flash_attention_backward" or
            "_efficient_attention_forward" or "_efficient_attention_backward";
        bool column = name.Contains("cudnn", StringComparison.Ordinal);
        bool efficient = name.Contains("efficient", StringComparison.Ordinal);
        bool math = name.EndsWith("_math_for_mps", StringComparison.Ordinal);
        bool bias = !name.Contains("flash", StringComparison.Ordinal);
        int n = efficient ? 32 : 3;
        const int heads = 2, keys = 2;
        int Index(int h, int row, int length) => 2 * (ordered ? row * heads + h : h * length + row);
        FxTensor Tensor(float[] x, int length) => Data(ordered ? [1, length, heads, 2] : [1, heads, length, 2], x);
        FxTensor Scores(float[] x) => Data([1, heads, n, keys], x);
        float[] q = new float[heads * n * 2], k = new float[heads * keys * 2], v = new float[k.Length];
        float[] y = new float[q.Length], dy = new float[q.Length], dq = new float[q.Length];
        float[] dk = new float[k.Length], dv = new float[k.Length];
        float[] rows = new float[heads * n], offsets = new float[rows.Length * keys];
        float[] weights = new float[offsets.Length], db = new float[offsets.Length];
        for (int h = 0; h < heads; ++h)
        {
            int a = Index(h, 0, keys), b = Index(h, 1, keys);
            k[a] = k[b + 1] = 1;
            v[a] = 2 + h;
            v[b] = 4 + h;
            v[b + 1] = 2;
            for (int t = 0; t < n; ++t)
            {
                int i = Index(h, t, n), row = h * n + t, score = 2 * row;
                float sign = (t + h) % 3 == 0 ? 1 : -1;
                q[i] = sign * .5f;
                q[i + 1] = -q[i];
                dy[i] = dy[i + 1] = 1;
                offsets[score + 1] = bias ? .25f : 0;
                double left = Math.Exp(q[i] * .5), right = Math.Exp(q[i + 1] * .5 + offsets[score + 1]);
                rows[row] = (float)Math.Log(left + right);
                float p = (float)(left / (left + right)), derivative = 4 * p * (1 - p);
                weights[score] = p;
                weights[score + 1] = 1 - p;
                y[i] = 4 + h - 2 * p;
                y[i + 1] = 2 - 2 * p;
                db[score] = -derivative;
                db[score + 1] = derivative;
                dq[i] = -.5f * derivative;
                dq[i + 1] = -dq[i];
                for (int j = 0; j < 2; ++j)
                {
                    dk[a + j] -= derivative * .5f * q[i + j];
                    dk[b + j] += derivative * .5f * q[i + j];
                    dv[a + j] += p;
                    dv[b + j] += 1 - p;
                }
            }
        }

        var schema = AtenOperations.Resolve(name, "")!;
        var options = new List<AtenArgument> { new AtenNumber("scale", .5) };
        foreach (var attribute in schema.Attributes)
        {
            switch (attribute.Name)
            {
                case "max_q" or "max_seqlen_q": options.Add(new AtenInteger(attribute.Name, n)); break;
                case "max_k" or "max_seqlen_k": options.Add(new AtenInteger(attribute.Name, keys)); break;
                case "compute_log_sumexp" or "bias_requires_grad": options.Add(new AtenFlag(attribute.Name, true)); break;
                case "return_debug_mask" or "is_causal": options.Add(new AtenFlag(attribute.Name, false)); break;
                case "grad_input_mask": options.Add(new AtenIntegers(attribute.Name, [1, 1, 1, 1])); break;
                case "dropout_p": options.Add(new AtenNumber(attribute.Name, 0)); break;
                case "custom_mask_type": options.Add(new AtenInteger(attribute.Name, 0)); break;
            }
        }

        FxTensor sums = Data(column ? [1, heads, n, 1] : [1, heads, n], rows);
        FxTensor result = Tensor(y, n);
        List<FxTensor> inputs = [Tensor(q, n), Tensor(k, keys), Tensor(v, keys)];
        if (bias && !(backward && column)) inputs.Add(Scores(offsets));
        if (!backward) return new([.. inputs], new([.. options]), [result, math ? Scores(weights) : sums]);
        inputs.Insert(0, Tensor(dy, n));
        inputs.Add(result);
        inputs.Add(sums);
        inputs.Add(new(FxElementType.Int64, [], BitConverter.GetBytes(0L)));
        inputs.Add(new(FxElementType.Int64, [], BitConverter.GetBytes(19L)));
        if (column) inputs.Add(Scores(offsets));
        List<FxTensor> expected = [Tensor(dq, n), Tensor(dk, keys), Tensor(dv, keys)];
        if (schema.Outputs.Length == 4) expected.Add(Scores(db));
        return new([.. inputs], new([.. options]), [.. expected]);
    }

    private static void Verify(FxTensor[] expected, IReadOnlyList<FxTensor> actual)
    {
        if (actual.Count != expected.Length) throw new InvalidDataException("Missing attention projections.");
        for (int i = 0; i < expected.Length; ++i)
        {
            if (actual[i].Type != FxElementType.Float32 || !actual[i].Shape.SequenceEqual(expected[i].Shape))
                throw new InvalidDataException("Incorrect attention projection shape.");
            var left = MemoryMarshal.Cast<byte, float>(expected[i].Data.AsSpan());
            var right = MemoryMarshal.Cast<byte, float>(actual[i].Data.AsSpan());
            for (int j = 0; j < left.Length; ++j)
                if (!float.IsFinite(right[j]) || Math.Abs(left[j] - right[j]) > 3e-5f * Math.Max(1f, Math.Abs(left[j])))
                    throw new InvalidDataException($"Attention projection {i}, element {j} differed.");
        }
    }
}
