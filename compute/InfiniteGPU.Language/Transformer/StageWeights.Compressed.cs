using InfiniteGPU.Compute.Execution;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Language.Transformer;

internal sealed partial class StageWeights : ICodebookWeights
{
    private readonly Dictionary<string, IMatrixRows> _readers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ActivationQuantization> _calibrations = new(StringComparer.Ordinal);

    private ActivationQuantization? Calibration(string name) =>
        _calibrations.TryGetValue(name, out var value) ? value : null;

    private void LoadPacked(TensorShape physical, GroupedPacking format, string key, IWeights tensors,
        StageDefinition definition, bool expert, bool stream, CancellationToken ct)
    {
        if (expert && stream)
        {
            _expertFiles.Add(key, format.Channels ? new(physical, tensors) :
                new(BlockMatrix.Grouped(physical, tensors), physical.Dimensions.Length == 3 ? checked((int)physical.Dimensions[0]) : 1));
            return;
        }
        IMatrixRows rows = format.Channels ? new ChannelMatrixRows(physical, tensors) :
            new BlockMatrixReader(BlockMatrix.Grouped(physical, tensors));
        if (stream) _readers.Add(key, rows);
        else using (rows) Materialize(rows, definition, key, ct);
    }

    // Expand once on capable hosts. Shorter budgets retain the same source through TiledLinear.
    private void Materialize(IMatrixRows rows, StageDefinition definition, string name, CancellationToken ct,
        int firstRow = 0, int? rowCount = null)
    {
        using var scope = NewDisposeScope();
        if (rows.Activation is { } input) _calibrations.Add(name, input);
        var packed = PackedDestination(definition, name, false);
        int count = rowCount ?? rows.Rows;
        if (rowCount != null && (rows.Transposed || firstRow < 0 || count < 1 || firstRow > rows.Rows - count))
            throw new InvalidDataException("Invalid classifier row range.");
        var (outputs, inputs) = rows.Transposed ? (rows.Columns, rows.Rows) : (count, rows.Columns);
        var target = packed?.view(outputs, inputs) ?? CpuStorage.Parameter([outputs, inputs], _target, _device);
        int height = Math.Min(count, Math.Max(1, PipelinePlanner.ConversionBufferBytes / sizeof(float) / rows.Columns));
        var reader = new MatrixTileReader(rows, _target);
        var staging = !rows.Transposed && target.is_cpu() && _target == reader.DType ? null : reader.Allocate(height);
        for (int first = 0; first < count;)
        {
            ct.ThrowIfCancellationRequested();
            using var tile = NewDisposeScope();
            int n = Math.Min(height, count - first);
            var part = target.narrow(rows.Transposed ? 1 : 0, first, n);
            var buffer = staging?.narrow(0, 0, n) ?? part;
            reader.Read(firstRow + first, n, buffer, ct);
            if (staging is not null) part.copy_(rows.Transposed ? buffer.t() : buffer);
            first += n;
        }
        _values.Add(name, target.DetachFromDisposeScope());
    }

    internal Tensor TiedScores(Tensor features, TensorSlice part, CancellationToken ct, IFrozenLinearDevice? device)
    {
        if (_values.TryGetValue(_tokens, out var local))
            return new FrozenMatrix(local, Calibration(_tokens)).Project(features, null, ct, null, device);
        return TiledLinear.Project(_readers[_tokens], features, null, ct, part.FirstToken, part.TokenCount);
    }

    private bool OpenCompressed(BlockMatrixIndex? index, WeightSlice tensor)
    {
        if (index?.For(tensor.Name) is not { } matrix) return false;
        if (matrix.Values.Name == tensor.Name) _readers.Add(tensor.Name, new BlockMatrixReader(matrix));
        return true;
    }

    Tensor IGatedWeights.Project(Tensor input, string name, CancellationToken ct)
    {
        string key = name + ".weight";
        var bias = Optional(name + ".bias");
        return Projection(key).Project(input, bias, ct, null, null);
    }

    Tensor IGatedWeights.PartialSum(Tensor input, string name, CancellationToken ct) =>
        Projection(name + ".weight").PartialSum(input, Optional(name + ".bias"), ct);

    Tensor ICodebookWeights.Lookup(string name, int[] ids, CancellationToken ct)
    {
        string key = name + ".weight";
        return _readers.TryGetValue(key, out var rows)
            ? TiledLinear.Lookup(rows, ids, ct).to(_target, _device)
            : this[key].index_select(0, tensor(ids, dtype: ScalarType.Int64, device: _device));
    }
}
