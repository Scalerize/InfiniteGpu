using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

internal sealed partial class QuantizedDecoderReference
{
    // Eliminate the recurrent state. For each value head the residuals solve a strictly
    // causal triangular system obtained by expanding all preceding key/value outer products.
    // The full time-by-time matrices are intentionally limited to this small reference test.
    private Tensor DeltaRule(Tensor x, string prefix, DeltaGeometry g)
    {
        int n = (int)x.size(0), h = g.ValueHeads, d = g.Channels, repeat = h / g.KeyHeads;
        Tensor P(string suffix) => Project(x, prefix + "in_proj_" + suffix + ".weight");
        Tensor Group(Tensor all, int offset, int width) =>
            all.reshape(n, g.KeyHeads, -1).narrow(2, offset, width).reshape(n, -1);

        Tensor qkv, z, beta, alpha;
        if (!g.JointProjection) (qkv, z) = (P("qkv"), P("z"));
        else
        {
            var all = P("qkvz");
            if (g.GroupedProjections)
            {
                qkv = cat([Group(all, 0, d), Group(all, d, d), Group(all, 2 * d, repeat * d)], 1);
                z = Group(all, (2 + repeat) * d, repeat * d);
            }
            else (qkv, z) = (all.narrow(1, 0, g.ConvWidth), all.narrow(1, g.ConvWidth, g.ValueWidth));
        }
        if (!g.JointRates) (beta, alpha) = (P("b"), P("a"));
        else
        {
            var rates = P("ba");
            (beta, alpha) = g.GroupedProjections
                ? (Group(rates, 0, repeat), Group(rates, repeat, repeat))
                : (rates.narrow(1, 0, h), rates.narrow(1, h, h));
        }
        var filter = _archive.Resolve(prefix + "conv1d.weight");
        using var rows = new DenseMatrixRows(filter with { Dimensions = [g.ConvWidth, g.Kernel] });
        var taps = Read(rows, 0, g.ConvWidth);
        var convolved = zeros_like(qkv);
        for (int lag = 0; lag < Math.Min(n, g.Kernel); lag++)
            convolved.narrow(0, lag, n - lag).add_(qkv.narrow(0, 0, n - lag) * taps.select(1, g.Kernel - 1 - lag));
        var input = convolved * convolved.sigmoid();

        var order = tensor(Enumerable.Range(0, h).Select(i =>
            (long)(g.RawParameters || g.GroupedProjections ? i / repeat : i % g.KeyHeads)).ToArray());
        Tensor Direction(int offset)
        {
            var vectors = input.narrow(1, offset, g.KeyWidth).reshape(n, g.KeyHeads, d);
            var scaled = vectors / (vectors.square().sum(-1, keepdim: true) + _model.Epsilon).sqrt();
            return scaled.index_select(1, order).transpose(0, 1);
        }
        var q = Direction(0) / Math.Sqrt(d);
        var k = Direction(g.KeyWidth);
        var v = input.narrow(1, 2 * g.KeyWidth, g.ValueWidth).reshape(n, h, d).transpose(0, 1);
        var rate = g.RawParameters ? -Vector(prefix + "A_log").exp() : Vector(prefix + "decay");
        var duration = (1 + (alpha + Vector(prefix + "dt_bias")).exp()).log();
        var integral = (duration * rate).t().cumsum(1);
        var decay = (integral.unsqueeze(2) - integral.unsqueeze(1)).tril().exp().tril();
        var coefficients = k.bmm(k.transpose(1, 2)) * decay.tril(-1);
        var steps = beta.sigmoid().t().unsqueeze(-1);
        var residuals = zeros_like(v);
        for (int i = 0; i < n; i++)
        {
            using var step = NewDisposeScope();
            var value = v.narrow(1, i, 1);
            if (i > 0) value = value - coefficients.narrow(1, i, 1).narrow(2, 0, i).bmm(residuals.narrow(1, 0, i));
            residuals.narrow(1, i, 1).copy_(value * steps.narrow(1, i, 1));
        }
        var hidden = (q.bmm(k.transpose(1, 2)) * decay).bmm(residuals);
        var normalized = hidden / (hidden.square().mean([-1], keepdim: true) + _model.Epsilon).sqrt();
        var output = (normalized * Vector(prefix + "norm.weight")).transpose(0, 1).reshape(n, g.ValueWidth);
        return Project(output * z * z.sigmoid(), prefix + "out_proj.weight");
    }
}
