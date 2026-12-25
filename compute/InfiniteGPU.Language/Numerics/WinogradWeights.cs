using InfiniteGPU.Compute.Planning;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Numerics;

/// <summary>One Strassen-Winograd level. The right operand is stored transposed as in linear layers.</summary>
internal sealed class WinogradWeights : IDisposable
{
    private readonly Tensor _e, _g, _h, _t1, _t2, _t3, _t4;

    internal WinogradWeights(Tensor weight)
    {
        if (weight.dim() != 2 || weight.dtype != ScalarType.Float32 || !weight.is_cpu() ||
            !new MatrixShape(2, weight.size(1), weight.size(0)).CanSplit)
            throw new ArgumentException("Expected even FP32 matrix dimensions.", nameof(weight));
        using var scope = NewDisposeScope();
        long n = weight.size(0) / 2, k = weight.size(1) / 2;
        // These are views of the mathematical right operand, not additional copies of the checkpoint.
        Tensor B(int row, int column) => weight.narrow(0, column * n, n).narrow(1, row * k, k);
        var e = B(0, 0);
        var f = B(0, 1);
        var g = B(1, 0);
        var h = B(1, 1);
        var t1 = f - e;
        var t2 = h - t1;
        var t3 = h - f;
        var t4 = t2 - g;
        _e = e.t().DetachFromDisposeScope();
        _g = g.t().DetachFromDisposeScope();
        _h = h.t().DetachFromDisposeScope();
        _t1 = t1.t().DetachFromDisposeScope();
        _t2 = t2.t().DetachFromDisposeScope();
        _t3 = t3.t().DetachFromDisposeScope();
        _t4 = t4.t().DetachFromDisposeScope();
    }

    internal Tensor Multiply(Tensor input, Tensor? bias = null)
    {
        using var scope = NewDisposeScope();
        long k = _e.size(0), n = _e.size(1);
        if (!input.is_cpu() || input.dtype != ScalarType.Float32 || input.size(-1) != 2 * k || !input.is_contiguous())
            throw new ArgumentException("Incompatible matrix layout.", nameof(input));
        long m = input.numel() / (4 * k);
        if (m < 1 || input.numel() != 4 * m * k) throw new ArgumentException("Expected an even number of rows.");
        var flat = input.view(2 * m, 2 * k);
        Tensor A(int row, int column) => flat.narrow(0, row * m, m).narrow(1, column * k, k);
        var a = A(0, 0);
        var b = A(0, 1);
        var c = A(1, 0);
        var d = A(1, 1);
        var s1 = c + d;
        var s2 = s1 - a;
        var s3 = a - c;
        var s4 = b - s2;
        var result = empty(2 * m, 2 * n, ScalarType.Float32, CPU);
        Tensor C(int row, int column) => result.narrow(0, row * m, m).narrow(1, column * n, n);
        // Accumulate directly into the four strided output views to avoid concatenating large temporaries.
        var u2 = a.mm(_e);
        C(0, 0).copy_(u2).addmm_(b, _g);
        u2.addmm_(s2, _t2);
        var u3 = u2.addmm(s3, _t3);
        C(1, 0).copy_(u3).addmm_(d, _t4, beta: 1, alpha: -1);
        var p5 = s1.mm(_t1);
        C(1, 1).copy_(u3).add_(p5);
        C(0, 1).copy_(u2).add_(p5).addmm_(s4, _h);
        if (bias is not null) result.add_(bias);
        if (input.dim() == 2) return result.MoveToOuterDisposeScope();
        var shape = input.shape;
        shape[^1] = 2 * n;
        return result.view(shape).MoveToOuterDisposeScope();
    }

    public void Dispose()
    {
        _e.Dispose();
        _g.Dispose();
        _h.Dispose();
        _t1.Dispose();
        _t2.Dispose();
        _t3.Dispose();
        _t4.Dispose();
    }
}
