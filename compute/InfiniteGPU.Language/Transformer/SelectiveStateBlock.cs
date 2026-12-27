using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace InfiniteGPU.Language.Transformer;

internal sealed class SelectiveStateBlock
{
    internal readonly record struct Inputs(Tensor Features, Tensor Gate, Tensor? State) : IDisposable
    {
        // The narrow gate is a view into a two-plane projection. Retain one independent
        // plane only. The recurrent state itself remains owned by the layer cache.
        internal Inputs Retain()
        {
            var copy = Gate.clone();
            return new(Features.DetachFromDisposeScope(), copy.DetachFromDisposeScope(), State);
        }

        public void Dispose()
        {
            Features.Dispose();
            Gate.Dispose();
        }
    }

    private readonly IGatedWeights _weights;
    private readonly SelectiveStateGeometry _geometry;
    private readonly FrozenMatrix.GradientStep? _gradient;
    private readonly int _segment;
    private readonly double _epsilon;
    private readonly int _width;
    private readonly string _normalization, _input, _parameters, _rates, _output;
    private readonly Tensor _kernel, _decay, _skip;
    private readonly Tensor? _bias;

    internal SelectiveStateBlock(IGatedWeights weights, TransformerShape shape, int layer,
        FrozenMatrix.GradientStep? gradient, int segment)
    {
        _weights = weights;
        _geometry = shape.StateSpace!;
        _gradient = gradient;
        _segment = segment;
        _epsilon = shape.Epsilon;
        _width = shape.Expansion;
        string root = FormattableString.Invariant($"{shape.LayerPrefix}{layer}.");
        _normalization = root + "norm.weight";
        string mixer = root + "mixer.";
        _input = mixer + "in_proj";
        _parameters = mixer + "x_proj";
        _rates = mixer + "dt_proj";
        _output = mixer + "out_proj";
        _kernel = weights[mixer + "conv1d.weight"];
        _bias = _geometry.ConvolutionBias ? weights[mixer + "conv1d.bias"] : null;
        _decay = weights[mixer + "A_log"];
        _skip = weights[mixer + "D"];
    }

    public Tensor Forward(Tensor residual, LayerCache? cache, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        var parameters = Parameters(residual, cache, out var inputs, ct);
        var update = Update(parameters, inputs, ct);
        if (_geometry.FloatResidual) residual = residual.to_type(ScalarType.Float32);
        return (residual + update).MoveToOuterDisposeScope();
    }

    // The local edge carries convolved features and the gate. Concatenating it with
    // the shared edge lets autograd return a single derivative for both inputs.
    internal Tensor TrainingPart(Tensor input, bool first, CancellationToken ct)
    {
        using var scope = NewDisposeScope();
        if (first)
        {
            var parameters = Parameters(input, null, out var saved, ct);
            return cat([parameters, saved.Features, saved.Gate], 1).MoveToOuterDisposeScope();
        }
        int width = _geometry.Projected;
        var local = new Inputs(input.narrow(1, width, _width), input.narrow(1, width + _width, _width), null);
        return Update(input.narrow(1, 0, width), local, ct).MoveToOuterDisposeScope();
    }

    internal Tensor Parameters(Tensor residual, LayerCache? cache, out Inputs inputs, CancellationToken ct)
    {
        var norm = _weights[_normalization];
        var normalized = DecoderBlock.Normalize(residual.to_type(norm.dtype), norm, _epsilon);
        var projected = _weights.Project(normalized, _input, ct);
        var features = projected.narrow(1, 0, _width);
        var gate = projected.narrow(1, _width, _width);
        var state = cache?.Selective(features, _geometry);
        var input = CausalConvolution.Activate(features, _kernel.view(_width, _geometry.Kernel), _bias, state?.History, ct);

        inputs = new(input, gate, state?.State);
        return _weights.Project(input, _parameters, ct);
    }

    internal Tensor Update(Tensor parameters, Inputs inputs, CancellationToken ct)
    {
        var (input, gate, state) = inputs;
        if (parameters.dtype != input.dtype) parameters = parameters.to_type(input.dtype);
        var rates = _weights.Project(parameters.narrow(1, 0, _geometry.Rank), _rates, ct);
        var step = F.softplus(rates.to_type(ScalarType.Float32));
        var write = parameters.narrow(1, _geometry.Rank, _geometry.States).to_type(ScalarType.Float32);
        var read = parameters.narrow(1, _geometry.Rank + _geometry.States, _geometry.States).to_type(ScalarType.Float32);
        var values = input.to_type(ScalarType.Float32);
        var response = SelectiveScan.Apply(values, step, write, read, _decay, state, _gradient, _segment, ct);
        var hidden = (response + values * _skip) * F.silu(gate.to_type(ScalarType.Float32));
        return _weights.Project(hidden.to_type(input.dtype), _output, ct);
    }
}
