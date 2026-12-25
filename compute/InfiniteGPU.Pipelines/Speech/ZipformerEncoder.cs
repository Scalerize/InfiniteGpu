using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>One acoustic window. Keep the high-resolution skip across cuts inside a reduced stack.</summary>
internal sealed class ZipformerEncoder(StageContext stage, ZipformerGeometry model)
{
    private readonly ModelWeights _weights = stage.Weights;
    private Tensor _bank = null!;
    private Tensor? _active, _residual;
    private int _first, _count;
    internal int Language { get; private set; }

    internal void Start(ZipformerFeatures features, int language, ReadOnlySpan<float> samples, int first, int outputFrames)
    {
        _bank = features.Embed(samples);
        Language = language;
        _first = first;
        int valid = checked((int)(_bank.size(0) + model.OutputReduction - 1) / model.OutputReduction);
        if (outputFrames > valid - first) throw new InvalidDataException("Incomplete multiresolution window.");
        _count = outputFrames;
        _bank = ZipformerMath.PadFrames(_bank, model.Alignment);
    }

    internal void Read(ActivationStream input, SpeechWindow windows)
    {
        var (width, group, additional) = model.StateAfter(stage.Start - 1);
        long frames = checked((long)windows.Frames * model.OutputReduction + model.Alignment);
        var high = ActivationLimit.Floats(2, frames, width);
        var bounds = ActivationLimit.Integers(3);
        Tensor[] data;
        if (group is null || additional == 0) data = input.ReadBounded(high, bounds);
        else
        {
            var low = ActivationLimit.Floats(2, (frames - 1) / group.Reduction + 1, group.Width);
            data = model.Projected ? input.ReadBounded(high, bounds, low, low) : input.ReadBounded(high, bounds, low);
        }
        var metadata = data[1];
        _bank = data[0];
        if (_bank.shape is not [var length, var channels] || channels != width ||
            length % model.Alignment != 0 || metadata.shape is not [3])
            throw new InvalidDataException("Invalid multi-resolution encoder state.");
        _first = metadata.select(0, 0).item<int>();
        _count = metadata.select(0, 1).item<int>();
        Language = metadata.select(0, 2).item<int>();
        if (_first < 0 || _count <= 0 || (long)_first + _count > (length + model.OutputReduction - 1) / model.OutputReduction ||
            (uint)Language >= model.Languages.Length)
            throw new InvalidDataException("Invalid acoustic window metadata.");
        if (group is null) return;
        if (additional == 0)
        {
            _active = _bank.view(_bank.shape);
            return;
        }
        long reduced = (length + group.Reduction - 1) / group.Reduction;
        for (int i = 2; i < data.Length; ++i)
            if (!data[i].shape.AsSpan().SequenceEqual([reduced, group.Width]))
                throw new InvalidDataException("Invalid reduced acoustic features.");
        _active = data[2];
        if (model.Projected) _residual = data[3];
    }

    internal void Write(ActivationStream output)
    {
        var metadata = tensor(new[] { _first, _count, Language });
        if (_active is null) output.Write(_bank, metadata);
        // A non-reducing group has no outer skip. If no tail channels survive it, only the live rows are needed.
        else if (model.StateAfter(stage.End - 1).Additional == 0)
            output.Write(_active, metadata);
        else if (_residual is null) output.Write(_bank, metadata, _active);
        else output.Write(_bank, metadata, _active, _residual);
    }

    private Tensor Channels(ZipformerStack group)
    {
        int prior = group.Index == 0 ? group.Width : model.Stacks[group.Index - 1].Width;
        int common = Math.Min(prior, group.Width);
        var source = _bank.narrow(1, 0, common);
        return common == group.Width ? source : nn.functional.pad(source, new long[] { 0, group.Width - common });
    }

    // OrthogonalLinear stores its training parameter at RMS 0.3. Apply the same effective matrix
    // on entry and transposed on exit, without ever making a scaled copy of a worker's weights.
    private static double ProjectionScale(long columns) => 1 / (0.3 * Math.Sqrt(columns));

    private void Enter(ZipformerStack group)
    {
        using var scope = NewDisposeScope();
        if (model.Projected)
        {
            var features = _bank.view(_bank.size(0) / group.Reduction, -1);
            var x = _weights.Linear(features, group.Prefix + "proj").mul_(ProjectionScale(features.size(1)));
            var scale = _weights[group.Prefix + "residual_scales"].select(0, 0);
            _residual = (x * scale).MoveToOuterDisposeScope();
            _active = x.mul_(_weights[group.Prefix + "input_scale"]).MoveToOuterDisposeScope();
        }
        else
        {
            var x = Channels(group);
            if (group.Nested) x = ZipformerMath.Downsample(x, _weights[group.Prefix + "downsample.bias"]);
            _active = x.MoveToOuterDisposeScope();
        }
    }

    private void Exit(ZipformerStack group)
    {
        using var scope = NewDisposeScope();
        if (model.Projected)
        {
            var projection = _weights[group.Prefix + "proj.weight"];
            var delta = _weights.Linear(_residual!, projection.transpose(0, 1)).mul_(ProjectionScale(projection.size(1)));
            _bank.add_(delta.view(_bank.shape));
            _residual!.Dispose();
            _residual = null;
        }
        else
        {
            var result = _active!;
            if (group.Nested)
            {
                var full = result.repeat_interleave(group.Reduction, 0).narrow(0, 0, _bank.size(0));
                var before = Channels(group);
                result = full.sub_(before).mul_(_weights[group.Prefix + "out_combiner.bypass_scale"]).add_(before);
            }
            // Later, narrower stacks replace only the leading channels of earlier high-resolution outputs.
            if (_bank.size(1) > group.Width)
            {
                var tail = _bank.narrow(1, group.Width, _bank.size(1) - group.Width);
                result = cat([result, tail], 1);
            }
            _bank.Dispose();
            if (ReferenceEquals(result, _active))
            {
                _bank = result;
                _active = null;
                return;
            }
            _bank = result.MoveToOuterDisposeScope();
        }
        _active!.Dispose();
        _active = null;
    }

    internal void Transform()
    {
        foreach (var group in model.Stacks)
        {
            if (group.First >= stage.End || group.Last < stage.Start) continue;
            if (stage.Runs(group.First)) Enter(group);
            using var attention = new ZipformerAttention(stage, group, model.Projected, _active!.size(0));
            var block = new ZipformerLayer(_weights, group, model.Projected, attention);
            int start = Math.Max(group.First, stage.Start), end = Math.Min(group.Last + 1, stage.End);
            for (int index = start; index < end; ++index)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                int layer = index - group.First;
                var next = block.Transform(_active, layer);
                _active.Dispose();
                _active = next;
                if (_residual is not null)
                {
                    using var scope = NewDisposeScope();
                    var scale = _weights[group.Prefix + "residual_scales"].select(0, layer + 1);
                    _residual.add_(next * scale);
                }
            }
            if (stage.Runs(group.Last)) Exit(group);
        }
    }

    internal Tensor Valid()
    {
        using var scope = NewDisposeScope();
        var output = model.Projected ? ZipformerMath.RmsNorm(_bank.view(-1, model.Width), _weights, "encoder.out_norm.") :
            ZipformerMath.Downsample(_bank, _weights["encoder.downsample_output.bias"]);
        return output.narrow(0, _first, _count).MoveToOuterDisposeScope();
    }
}
