using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;

namespace InfiniteGPU.Language.Transformer;

internal sealed partial class StageWeights
{
    private readonly Dictionary<string, ExpertMatrixFile> _expertFiles = new(StringComparer.Ordinal);
    private readonly ExpertFiles? _expertShards;
    private readonly Dictionary<string, IMatrixRows>? _heldExperts;
    internal bool ReuseExperts => _heldExperts != null;

    internal bool SplitBank(ReadOnlySpan<ExpertKeys> keys, int count)
    {
        if (_expertFiles.Count == 0) return false;
        int first = Phase(keys[0], 0);
        if (keys.Length == 1) return first != Phase(keys[0], count - 1);
        foreach (var key in keys[1..])
            if (first != Phase(key, 0)) return true;
        return false;

        int Phase(ExpertKeys key, int index) => _expertFiles.GetValueOrDefault(key.Gate)?.Phase(index) ?? -1;
    }

    internal void Visit(ExpertKeys keys, int index, CancellationToken ct) =>
        _expertFiles.GetValueOrDefault(keys.Gate)?.Visit(index, ct);

    internal void Release(ExpertKeys keys)
    {
        ReleaseKey(keys.Gate);
        if (keys.Up != null) ReleaseKey(keys.Up);
        ReleaseKey(keys.Down);

        void ReleaseKey(string name)
        {
            if (_heldExperts!.Remove(name, out var matrix)) matrix.Dispose();
        }
    }

    internal FrozenMatrix Expert(string key, int index, int stackedCount, bool reuse)
    {
        if (_expertFiles.TryGetValue(key, out var file))
        {
            if (reuse && _heldExperts != null)
            {
                if (!_heldExperts.TryGetValue(key, out var rows))
                    _heldExperts[key] = rows = file.Open(0);
                return new(rows, false);
            }
            return new(file, stackedCount == 0 ? 0 : index, Gradient);
        }
        var weights = this[key];
        if (stackedCount == 0) return new(weights, Calibration(key));
        // Safetensors retains the leading expert axis. Materialized GGML projections
        // were expanded into a contiguous matrix of rows in expert order.
        var stacked = weights.ndim == 3 ? weights : weights.view(stackedCount, -1, weights.size(-1));
        return new(stacked.select(0, index), Calibration(key));
    }
}
