using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal sealed partial class StageWeights
{
    // Allocate packed rows only when a conversion or device transfer is already necessary.
    // The individual projections remain views into this same storage for training and long prompts.
    private readonly Dictionary<string, Tensor> _packed = new(StringComparer.Ordinal);

    internal Tensor? Packed(string prefix) => _calibrations.Count == 0 ? _packed.GetValueOrDefault(prefix) : null;

    // Sharing a multiplication is valid only when all projections would round
    // the same inputs. Their independently calibrated views remain available.
    internal FrozenMatrix PackedProjection(string prefix, bool attention)
    {
        if (!_packed.TryGetValue(prefix, out var matrix)) return default;
        if (_calibrations.Count == 0) return new(matrix);
        var first = Calibration(prefix + (attention ? "q_proj.weight" : "gate_proj.weight"));
        if (first != Calibration(prefix + (attention ? "k_proj.weight" : "up_proj.weight")) ||
            attention && first != Calibration(prefix + "v_proj.weight")) return default;
        return new(matrix, first);
    }

    private Tensor? PackedDestination(StageDefinition stage, string name, bool canMap)
    {
        // BF16 rounds each input-gradient contribution before accumulation. Keep that order
        // and leave accelerator training to its native implementation.
        if (stage.Workload.Training && (_target != ScalarType.Float32 || _device.type != TorchSharp.DeviceType.CPU))
            return null;
        var shape = LocalShape;
        // The depth decoder has independent expansion and head widths.
        if (shape.Hybrid is { Feedback: not null } text &&
            !name.StartsWith(text.Prefix + "layers.", StringComparison.Ordinal)) return null;
        const string query = "q_proj.weight";
        const string key = "k_proj.weight";
        const string value = "v_proj.weight";
        string gate = shape.Hybrid == null ? "gate_proj.weight" : "w1.weight";
        string up = shape.Hybrid == null ? "up_proj.weight" : "w3.weight";
        if (!shape.AttentionBias && shape.Latent == null && (shape.Delta == null || name.Contains(".self_attn.", StringComparison.Ordinal)))
        {
            if (name.EndsWith(query, StringComparison.Ordinal))
                return Allocate(name[..^query.Length], shape.ProjectedQueryWidth, 2L * shape.KeyValueWidth);
            if (name.EndsWith(key, StringComparison.Ordinal))
                return Part(name[..^key.Length], shape.ProjectedQueryWidth, shape.KeyValueWidth);
            if (name.EndsWith(value, StringComparison.Ordinal))
                return Part(name[..^value.Length], (long)shape.ProjectedQueryWidth + shape.KeyValueWidth, shape.KeyValueWidth);
        }
        if (!shape.FeedForwardBias && (shape.Gated == null || !name.EndsWith(".self_attn.gate_proj.weight", StringComparison.Ordinal)) &&
            (shape.Experts == null ||
            !name.Contains(".experts.", StringComparison.Ordinal) && !name.Contains(".shared_expert.", StringComparison.Ordinal) &&
            !name.Contains(".shared_experts.", StringComparison.Ordinal)))
        {
            if (name.EndsWith(gate, StringComparison.Ordinal))
                return Allocate(name[..^gate.Length], shape.Expansion, shape.Expansion);
            if (name.EndsWith(up, StringComparison.Ordinal))
                return Part(name[..^up.Length], shape.Expansion, shape.Expansion);
        }
        return null;

        Tensor? Allocate(string prefix, int rows, long extra)
        {
            if (canMap) return null;
            var packed = CpuStorage.Parameter([rows + extra, shape.Width], _target, _device);
            _packed.Add(prefix, packed.DetachFromDisposeScope());
            return packed.narrow(0, 0, rows).view(-1);
        }

        Tensor? Part(string prefix, long start, int count) =>
            _packed.TryGetValue(prefix, out var matrix) ? matrix.narrow(0, start, count).view(-1) : null;
    }
}
