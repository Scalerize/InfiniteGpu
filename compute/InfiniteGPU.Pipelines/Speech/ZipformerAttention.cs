using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using TorchSharp;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Relative attention over acoustic frames. Position indices are represented by strides.</summary>
internal sealed class ZipformerAttention(StageContext stage, ZipformerStack stack, bool projected, long length) : IDisposable
{
    private readonly ModelWeights _weights = stage.Weights;
    private readonly Tensor _basis = projected ? AngularBasis(length, stack.Basis) : CompressedBasis(length, stack.Basis);

    private static Tensor CompressedBasis(long n, int size)
    {
        using var scope = NewDisposeScope();
        double root = Math.Sqrt(size);
        var offsets = arange(1 - n, n, dtype: ScalarType.Float32).unsqueeze(1);
        var compressed = offsets.sign() * offsets.abs().div_(root).log1p() * root;
        var angles = (compressed * (2 * Math.PI / size)).atan() * arange(1, size / 2 + 1, dtype: ScalarType.Float32);
        var positions = torch.stack([angles.cos(), angles.sin()], -1).flatten(1);
        positions.select(1, size - 1).fill_(1);
        return positions.MoveToOuterDisposeScope();
    }

    private static Tensor AngularBasis(long n, int size)
    {
        // Fourier transform of triangular filters on a logarithmic frequency grid. Use double precision
        // for the nearly coincident cosines near zero, then store one float32 basis per resolution.
        int bands = size / 2;
        var frequencies = new double[bands];
        for (int i = 1; i < bands; ++i)
            frequencies[i] = Math.PI * 0.001 * (Math.Exp(Math.Log(1001) * i / (bands - 1)) - 1);
        int middle = checked((int)(n - 1) * size);
        var basis = new float[checked(2 * middle + size)];
        for (int i = 0; i < bands; ++i)
        {
            double center = frequencies[i];
            double left = i == 0 ? frequencies[1] : center - frequencies[i - 1];
            double right = i + 1 == bands ? left : frequencies[i + 1] - center;
            basis[middle + i] = 1f;
            for (int lag = 1; lag < n; ++lag)
            {
                double scale = 2 / ((left + right) * lag * lag);
                var (sin, cos) = Math.SinCos(center * lag);
                var (sa, ca) = Math.SinCos((center + left) * lag);
                var (sb, cb) = Math.SinCos((center - right) * lag);
                int positive = middle + lag * size + i, negative = middle - lag * size + i;
                basis[positive] = basis[negative] = (float)(scale * ((cos - ca) / left + (cos - cb) / right));
                float imaginary = (float)(scale * ((sin - sa) / left + (sin - sb) / right));
                basis[positive + bands] = imaginary;
                basis[negative + bands] = -imaginary;
            }
        }
        using var scope = NewDisposeScope();
        return tensor(basis).view(2 * n - 1, size).MoveToOuterDisposeScope();
    }

    private Tensor Heads(Tensor x) => x.view(x.size(0), stack.Heads, -1).transpose(0, 1);

    // Reused probabilities are kept once for all three attention paths. A single value path can instead
    // consume each tile immediately, avoiding the quadratic output buffer.
    internal Tensor Compute(Tensor input, string prefix, Tensor? values = null)
    {
        using var scope = NewDisposeScope();
        var x = projected ? ZipformerMath.RmsNorm(input, _weights, prefix + "in_norm.") : input;
        var qkp = _weights.Linear(x, prefix + (projected ? "qkp_in_proj" : "in_proj"));
        long width = (long)stack.Query * stack.Heads;
        var query = Heads(qkp.narrow(1, 0, width));
        if (projected) query.mul_(1 / Math.Sqrt(stack.Query));
        var keys = Heads(qkp.narrow(1, width, width)).transpose(1, 2);
        var position = Heads(qkp.narrow(1, 2 * width, (long)stack.Heads * stack.Position));
        var projection = _weights[prefix + (projected ? "rel_pos.weight" : "linear_pos.weight")].view(-1, stack.Basis);
        var locations = Heads(_weights.Linear(_basis, projection)).transpose(1, 2);
        long step = stack.AttentionRows(length);
        var heads = values is null ? null : Heads(values);
        var result = step < length ? empty(stack.Heads, length, heads?.size(2) ?? length) : null;
        for (long offset = 0; offset < length; offset += step)
        {
            stage.Cancellation.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            long count = Math.Min(length - offset, step);
            var relative = position.narrow(1, offset, count).bmm(locations);
            var bias = relative.as_strided([stack.Heads, count, length], [count * (2 * length - 1), 2 * length - 2, 1],
                length - 1 - offset);
            var scores = query.narrow(1, offset, count).bmm(keys).add_(bias).softmax(-1);
            var output = heads is null ? scores : scores.bmm(heads);
            if (result is null) result = output.MoveToOuterDisposeScope();
            else result.narrow(1, offset, count).copy_(output);
        }
        return (values is null ? result! : result!.transpose(0, 1).reshape(length, -1)).MoveToOuterDisposeScope();
    }

    internal Tensor Apply(Tensor probabilities, Tensor values) =>
        probabilities.bmm(Heads(values)).transpose(0, 1).reshape(length, -1);

    public void Dispose() => _basis.Dispose();
}
