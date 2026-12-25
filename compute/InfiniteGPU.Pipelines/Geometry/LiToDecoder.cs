using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Pipelines.Runtime;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Geometry;

/// <summary>Decode unnormalized shape tokens into an occupancy grid and Gaussian splats.
/// A stage can start and stop at any decoder block. The latent is retained only while needed.</summary>
internal sealed class LiToDecoder(StageContext stage, LiToConfiguration config, int start, bool sequential = false)
{
    private readonly LiToPerceiver _network = new(stage.Weights, config, stage.Limits.PrefillChunkTokens, stage.Cancellation);
    private Tensor? _latent;
    private Tensor? _projection;
    private Tensor? _state;
    private Tensor? _occupied;

    internal PipelineReply Run(Tensor? latent)
    {
        config.Validate();
        int first = Math.Max(0, stage.Start - start);
        int end = Math.Min(config.BlockCount, stage.End - start);
        if (start < 0 || first >= end || (stage.Last != (end == config.BlockCount)))
            throw new InvalidDataException("Mismatched geometry stage.");
        using var scope = NewDisposeScope();
        stage.Cancellation.ThrowIfCancellationRequested();
        Restore(first, latent);
        bool separate = sequential || first >= config.VoxelBlocks && first < config.PointStart && end > config.PointStart;
        if (first < config.VoxelBlocks) VoxelStages(first, end, separate);
        if (end > config.VoxelBlocks && first < config.PointStart) VolumeStages(first, end, separate);
        if (end > config.PointStart && PointStages(first, end, separate) is { } reply) return reply;
        return Save(end);
    }

    private void Restore(int block, Tensor? latent)
    {
        if (block == 0)
        {
            if (latent is null)
            {
                using var input = new ActivationStream(stage, false);
                latent = input.Read(1)[0];
                input.ExpectEnd();
            }
            if (latent.dtype != ScalarType.Float32 ||
                !(latent.shape.AsSpan().SequenceEqual([1L, config.NumLatent, config.DimLatent]) ||
                  latent.shape.AsSpan().SequenceEqual([(long)config.NumLatent, config.DimLatent])))
                throw new InvalidDataException("Invalid geometry tokens.");
            _latent = latent.reshape(config.NumLatent, config.DimLatent);
            return;
        }
        if (latent is not null) throw new InvalidDataException("Unexpected geometry tokens.");
        using var frame = new ActivationStream(stage, false);
        if (block < config.VoxelBlocks)
        {
            var values = frame.Read(3);
            (_latent, _projection, _state) = (values[0], values[1], values[2]);
            Check(_projection, config.NumLatent, config.VoxelWidth);
            Check(_state, config.QueryCount, config.VoxelWidth);
        }
        else if (block < config.PointStart)
        {
            var values = frame.Read(2);
            (_latent, _state) = (values[0], values[1]);
            var grid = config.Grid(block - config.VoxelBlocks);
            Check(_state, grid.InputSize, grid.InputSize, grid.InputSize,
                block == config.VoxelBlocks ? config.VoxelChannels : grid.InputChannels);
        }
        else if (block == config.PointStart)
        {
            var values = frame.Read(2);
            (_latent, _occupied) = (values[0], values[1]);
        }
        else if (block == config.BlockCount - 1)
        {
            var values = frame.Read(2);
            (_occupied, _state) = (values[0], values[1]);
        }
        else
        {
            var values = frame.Read(3);
            (_latent, _occupied, _state) = (values[0], values[1], values[2]);
        }
        frame.ExpectEnd();
        if (_latent is not null) Check(_latent, config.NumLatent, config.DimLatent);
    }

    private PipelineReply Save(int end)
    {
        using var frame = new ActivationStream(stage, true);
        if (end < config.VoxelBlocks) frame.Write(Require(_latent), Require(_projection), Require(_state));
        else if (end < config.PointStart) frame.Write(Require(_latent), Require(_state));
        else if (end == config.PointStart) frame.Write(Require(_latent), Require(_occupied));
        else if (end == config.BlockCount - 1) frame.Write(Require(_occupied), Require(_state));
        else frame.Write(Require(_latent), Require(_occupied), Require(_state));
        return new(Format: "igpa");
    }

    private void VoxelStages(int first, int end, bool separate)
    {
        using var section = separate ? stage.Weights.Component(LiToConfiguration.Voxel[..^1], sequential: true) : null;
        string prefix = separate ? "" : LiToConfiguration.Voxel;
        var weights = section ?? stage.Weights;
        var network = section == null ? _network :
            new LiToPerceiver(weights, config, stage.Limits.PrefillChunkTokens, stage.Cancellation, voxel: prefix);
        if (first == 0)
        {
            _projection = weights.Linear(Require(_latent), prefix + "input_linear");
            _state = network.VoxelQueries();
        }
        var x = Require(_state);
        var context = Require(_projection);
        for (int i = first; i < Math.Min(config.VoxelBlocks, end); ++i)
            network.Update(x, context, i);
        if (end < config.VoxelBlocks) return;
        context.Dispose();
        _projection = null;
        using var scope = NewDisposeScope();
        string output = prefix + "final_layer.";
        var normalized = weights.Norm(x, output + "norm_final", 1e-6);
        int r = config.Resolution;
        _state = weights.Linear(normalized, output + "linear")
            .reshape(r, r, r, config.VoxelChannels).MoveToOuterDisposeScope();
        x.Dispose();
    }

    private void VolumeStages(int first, int end, bool separate)
    {
        using var section = separate ? stage.Weights.Component(LiToConfiguration.Volume[..^1], sequential: true) : null;
        var volume = new LiToVolume(section ?? stage.Weights, config, stage.Limits.PrefillChunkTokens, stage.Cancellation,
            separate ? "" : LiToConfiguration.Volume);
        for (int i = Math.Max(config.VoxelBlocks, first); i < Math.Min(config.PointStart, end); ++i)
        {
            var input = Require(_state);
            var result = volume.Transform(input, i - config.VoxelBlocks);
            input.Dispose();
            if (i + 1 == config.PointStart)
            {
                _state = null;
                _occupied = result;
                ValidateOccupancy(result);
            }
            else _state = result;
        }
    }

    private PipelineReply? PointStages(int first, int end, bool separate)
    {
        var occupied = Require(_occupied);
        int count = ValidateOccupancy(occupied);
        if (_state is not null) Check(_state, Math.Max(count, 1), config.PointWidth);
        using var section = separate ? stage.Weights.Component(LiToConfiguration.Point[..^1], sequential: true) : null;
        var network = section == null ? _network :
            new LiToPerceiver(section, config, stage.Limits.PrefillChunkTokens, stage.Cancellation, "");
        var writer = new LiToPly(stage, config, network);
        if (count == 0)
        {
            if (stage.Last) return writer.Write(null, null);
            _state ??= zeros([1, config.PointWidth], ScalarType.Float32);
            return null;
        }

        var positions = LiToWindowPlan.Centres(config.GridSize, count, occupied);
        _state ??= network.PointQueries(positions);
        if (first < config.BlockCount - 1)
        {
            var windows = new LiToWindowPlan[Math.Min(config.PointSelfLayers, 2)];
            for (int i = 0; i < windows.Length; ++i)
                windows[i] = new(positions, config.WindowSize, i != 0, network.Tiles.Point);
            for (int i = Math.Max(first, config.PointStart); i < Math.Min(end, config.BlockCount - 1); ++i)
                network.Update(_state, Require(_latent), i - config.PointStart, windows);
        }
        return stage.Last ? writer.Write(positions, _state) : null;
    }

    private int ValidateOccupancy(Tensor indices)
    {
        if (indices.dtype != ScalarType.Int32 || indices.shape is not [> 0] || indices.numel() > config.GridCells)
            throw new InvalidDataException("Invalid occupancy index tensor.");
        var ids = MemoryMarshal.Cast<byte, int>(indices.bytes);
        if (ids is [-1]) return 0;
        if (ids.Length > config.CellLimit(stage.Limits.MaxOutputMiB))
            throw new InvalidDataException("Gaussian geometry exceeds TaskLimits:Pipelines:MaxOutputMiB.");
        int previous = -1;
        foreach (int id in ids)
        {
            if (id <= previous || id >= config.GridCells) throw new InvalidDataException("Invalid occupied cell.");
            previous = id;
        }
        return ids.Length;
    }

    private static void Check(Tensor value, params ReadOnlySpan<long> shape)
    {
        if (value.dtype != ScalarType.Float32 || !value.shape.AsSpan().SequenceEqual(shape))
            throw new InvalidDataException("Invalid geometry activation.");
    }

    private static Tensor Require(Tensor? value) => value ?? throw new InvalidDataException("Missing geometry activation.");
}
