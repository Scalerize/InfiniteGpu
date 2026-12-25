using InfiniteGPU.Compute.Models;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Speech;

/// <summary>Expand predicted durations once in time order, reusing the overlap across adjacent tiles.</summary>
internal sealed class VitsTimeline(Tensor statistics, long[] durations, long frames, int margin, float scale)
{
    private int Width => checked((int)(statistics.size(1) / 2));
    private long _position, _produced, _consumed;
    private int _token, _cursor;
    private readonly Tensor _overlap = empty(1, statistics.size(1) / 2, 2L * margin);
    // The random draw shape depends only on the signal, never on a worker's tile or partition.
    private readonly Tensor _noise = empty(1, statistics.size(1) / 2,
        Math.Min(frames, Math.Max(1L, FeatureMatrixFile.ChunkBytes / sizeof(float) / (statistics.size(1) / 2))));

    internal bool End => _position == frames;

    internal WaveformTile Next(int tile)
    {
        using var scope = NewDisposeScope();
        int count = (int)Math.Min(tile, frames - _position);
        int left = (int)Math.Min(margin, _position);
        long end = Math.Min(frames, _position + count + margin);
        int valid = checked((int)(end - _produced));
        int reused = checked((int)(_produced - _position + left));
        int length = checked(valid + reused);
        var values = empty(1, Width, length);
        if (reused > 0) values.narrow(2, 0, reused).copy_(_overlap.narrow(2, 0, reused));
        if (valid > 0) Project(values.narrow(2, reused, valid), valid);
        _position += count;
        _produced = end;
        if (!End)
        {
            long keep = _produced - Math.Max(0, _position - margin);
            _overlap.narrow(2, 0, keep).copy_(values.narrow(2, length - keep, keep));
        }
        return new(values.MoveToOuterDisposeScope(), left, count);
    }

    private void Project(Tensor output, int length)
    {
        var ids = GC.AllocateUninitializedArray<long>(length);
        for (int i = 0; i < length;)
        {
            while (_consumed == durations[_token])
            {
                _token++;
                _consumed = 0;
            }
            int next = (int)Math.Min(length - i, durations[_token] - _consumed);
            ids.AsSpan(i, next).Fill(_token);
            i += next;
            _consumed += next;
        }
        var rows = statistics.index_select(2, tensor(ids));
        var mean = rows.narrow(1, 0, Width);
        if (scale == 0)
        {
            output.copy_(mean);
            return;
        }
        int batch = checked((int)_noise.size(2));
        for (int i = 0; i < length;)
        {
            using var scope = NewDisposeScope();
            if (_cursor == 0) _noise.copy_(randn_like(_noise));
            int next = Math.Min(length - i, batch - _cursor);
            output.narrow(2, i, next).copy_(_noise.narrow(2, _cursor, next));
            _cursor = (_cursor + next) % batch;
            i += next;
        }
        output.mul_(rows.narrow(1, Width, Width).exp_()).mul_(scale).add_(mean);
    }
}
