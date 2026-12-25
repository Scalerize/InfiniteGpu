using InfiniteGPU.Pipelines.Runtime;
using InfiniteGPU.Pipelines.Vision;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Text;

/// <summary>A frame is borrowed during encoding. Stop at an IGPA boundary or retain only the projected rows
/// that the local decoder needs. Frame order is preserved across files from parallel producers.</summary>
internal sealed class MediaSequence(int width, int positions) : IDisposable
{
    internal List<Tensor> Features { get; } = [];
    private readonly List<MediaSpan> _spans = [];
    private int _expected;
    private long _rows;

    internal MediaSpan[] Spans() => [.. _spans];

    internal void Add(Tensor value, int index, int count, int tenths, HybridVisionGrid grid = default)
    {
        Check(value, width, positions);
        int rows = checked((int)value.size(0));
        _rows = checked(_rows + rows);
        if (index != _spans.Count || count < 1 || index >= count || index > 0 && count != _expected ||
            _rows > positions || index > 0 && tenths < _spans[^1].Tenths)
            throw new InvalidDataException("Invalid media sequence or order.");
        _expected = count;
        _spans.Add(new(rows, tenths, TileRows: grid.TileRows, TileColumns: grid.TileColumns,
            Height: grid.Height, Width: grid.Width));
        Features.Add(value.DetachFromDisposeScope());
    }

    internal static void Check(Tensor x, int width, int positions)
    {
        if (x.dtype != ScalarType.Float32 || x.shape is not [var rows, var d] || rows < 1 || rows > positions || d != width)
            throw new InvalidDataException("Incompatible media activation.");
    }

    private void Complete()
    {
        if (_expected == 0 || _expected != Features.Count) throw new InvalidDataException("Incomplete media sequence.");
    }

    public void Dispose()
    {
        foreach (var feature in Features) feature.Dispose();
    }

    internal void EncodeVision(StageContext stage, IVisionGridEncoder encoder, int boundary, int merge,
        bool video, bool tiled = false)
    {
        using var sink = stage.End <= boundary ? new ActivationStream(stage, true) : null;
        int first = Math.Max(0, stage.Start - 1), end = Math.Min(boundary - 2, stage.End - 1);
        var bounds = encoder.Bounds(video);
        bool projected = stage.Start == boundary;
        long total = 0;
        if (stage.First) encoder.Embed(video, Consume);
        else
        {
            using var source = new ActivationStream(stage, false);
            var features = projected ? ActivationLimit.Floats(2, bounds.GroupRows / merge / merge, width)
                : ActivationLimit.Floats(2, bounds.GroupRows, encoder.FeatureWidth);
            var coordinates = ActivationLimit.Integers(tiled ? 7 : 5);
            while (!source.End)
            {
                stage.Cancellation.ThrowIfCancellationRequested();
                using var scope = NewDisposeScope();
                var values = source.ReadBounded(features, coordinates);
                Consume(new(values[0], HybridVisionGrid.Read(values[1])));
            }
        }
        if (sink == null) Complete();

        void Consume(HybridVisionFrame frame)
        {
            using var scope = NewDisposeScope();
            var grid = frame.Grid;
            total = checked(total + grid.Rows);
            if (grid.Rows > bounds.GroupRows || grid.Count > bounds.Groups || total > bounds.TotalRows ||
                grid.TileRows > 0 && !tiled || video != (grid.Tenths >= 0))
                throw new InvalidDataException("Media activation exceeds its reserved grid.");
            if (first < end) frame = encoder.Transform(frame, new(first, end - first));
            var x = projected || !stage.Runs(boundary - 1) ? frame.Features : encoder.Project(frame);
            if (sink != null) sink.Write(x, grid.Pack());
            else
            {
                if (grid.Height % merge != 0 || grid.Width % merge != 0 ||
                    x.size(0) != grid.Rows / merge / merge)
                    throw new InvalidDataException("Projected patches do not match the grid.");
                Add(x, grid.Index, grid.Count, grid.Tenths, grid);
            }
        }
    }
}
