using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>A fixed number of time steps for the global view and the three local crops.
/// Keep both interpolation neighbours until the global decibel floor is known.</summary>
internal sealed class MelViews
{
    private readonly int _frames, _delta;
    private readonly bool _fuse, _gather;
    private readonly Tensor _views;
    private readonly Neighbours? _left, _right;
    private readonly Tensor? _fraction;

    internal MelViews(int frames, int total, int bands, bool fuse, bool gather)
    {
        _frames = frames;
        _delta = total - frames;
        _fuse = fuse;
        _gather = gather;
        _views = empty(_delta == 0 ? 1 : 5, frames, bands);
        if (_delta == 0) return;

        var left = new long[frames];
        var right = new long[frames];
        var blend = new float[frames];
        float ratio = (float)total / frames;
        for (int i = 0; i < frames; ++i)
        {
            // Half-pixel centers, matching bilinear resize with align_corners=false and unchanged bands.
            float position = ratio * (i + .5f) - .5f;
            left[i] = Math.Min((long)position, total - 1);
            right[i] = Math.Min(left[i] + 1, total - 1);
            blend[i] = Math.Clamp(position - left[i], 0f, 1f);
        }
        _left = new(left, gather);
        _right = new(right, gather);
        _fraction = tensor(blend).unsqueeze(1);
    }

    internal int Source(int row)
    {
        int view = Math.DivRem(row, _frames, out int phase);
        return view switch
        {
            0 => _left![phase],
            1 => _right![phase],
            2 => phase,
            3 => phase + _delta / 2,
            4 => phase + _delta,
            _ => throw new ArgumentOutOfRangeException(nameof(row))
        };
    }

    internal void Append(int first, int count, Tensor rows)
    {
        if (_gather)
        {
            _views.flatten(0, 1).narrow(0, first, count).copy_(rows);
            return;
        }
        if (_delta == 0)
        {
            _views[0].narrow(0, first, count).copy_(rows);
            return;
        }
        _left!.Append(first, count, rows, _views[0]);
        _right!.Append(first, count, rows, _views[1]);
        Crop(2, 0);
        Crop(3, _delta / 2);
        Crop(4, _delta);

        void Crop(int view, int offset)
        {
            int start = Math.Max(first, offset);
            int length = Math.Min(first + count, offset + _frames) - start;
            if (length > 0) _views[view].narrow(0, start - offset, length).copy_(rows.narrow(0, start - first, length));
        }
    }

    internal Tensor Finish(float highest, double? topDb)
    {
        if (topDb is { } ceiling) _views.clamp_min_(highest - ceiling);
        if (_delta == 0)
        {
            var raster = _views.unsqueeze(0);
            return _fuse ? raster.expand(1, 4, _frames, _views.size(2)) : raster;
        }
        _views[1].mul_(_fraction!).add_(_views[0] * (1 - _fraction!));
        return _views.narrow(0, 1, 4).unsqueeze(0);
    }

    private sealed class Neighbours(long[] positions, bool gather)
    {
        private readonly Tensor? _indices = gather ? null : tensor(positions);
        private int _next;
        internal int this[int index] => checked((int)positions[index]);

        internal void Append(int first, int count, Tensor input, Tensor output)
        {
            int start = _next;
            while (_next < positions.Length && positions[_next] < first + count) ++_next;
            if (_next == start) return;
            var local = _indices!.narrow(0, start, _next - start) - first;
            output.narrow(0, start, _next - start).copy_(input.index_select(0, local));
        }
    }
}
