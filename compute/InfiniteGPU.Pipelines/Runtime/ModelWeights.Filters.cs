using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Models;
using InfiniteGPU.Compute.Planning;
using InfiniteGPU.Language.Numerics;
using static TorchSharp.torch;

namespace InfiniteGPU.Pipelines.Runtime;

internal sealed partial class ModelWeights
{
    private ProjectionTiles.Filters? _filters;

    // Install the same filter roles as the scheduler before reserving any
    // widened weights. Child sections inherit them when they are opened.
    internal void UseFilters(PipelineFamily family, ImageLayers? graph = null, DepthwiseImageGeometry? depthwise = null,
        string? recurrentStem = null)
    {
        if (!extendedStreaming || streamFromBytes <= 0 || _filters.HasValue) return;
        if (_storage != null) throw new InvalidOperationException("The weight storage has already been allocated.");
        _filters = new(family, graph, depthwise, recurrentStem);
    }

    internal long[] KernelShape(string name, int rank)
    {
        var shape = Describe(name + ".weight").Dimensions;
        if (shape.Length != rank) throw new InvalidDataException("Unexpected convolution filter rank.");
        return shape;
    }

    internal Tensor Convolve(Tensor input, string name, long[] strides, long[] padding,
        long[]? dilation = null, long groups = 1, bool? hasBias = null,
        KernelLayout layout = KernelLayout.OutputInputSpatial)
    {
        var shape = Describe(name + ".weight").Dimensions;
        if (layout == KernelLayout.OutputSpatialInput && shape.Length == 4)
            shape = [shape[0], shape[3], shape[1], shape[2]];
        else if (layout != KernelLayout.OutputInputSpatial)
            throw new InvalidDataException("A streamed filter requires output channels first.");
        if (shape.Length is not (3 or 4 or 5) || input.ndim != shape.Length || groups < 1 ||
            shape[0] < 1 || shape[0] % groups != 0 || shape[1] < 1 || input.size(1) != checked(shape[1] * groups) ||
            strides.Length != shape.Length - 2 || padding.Length != strides.Length ||
            dilation != null && dilation.Length != strides.Length)
            throw new InvalidDataException("Mismatched convolution dimensions.");
        long plane = input.size(0);
        for (int i = 0; i < strides.Length; i++)
        {
            long spacing = dilation?[i] ?? 1;
            long available = checked(input.size(i + 2) + 2 * padding[i] - (shape[i + 2] - 1) * spacing - 1);
            if (strides[i] <= 0 || spacing <= 0 || shape[i + 2] <= 0 || available < 0 || padding[i] < 0)
                throw new InvalidDataException("Invalid convolution stride or padding.");
            plane = checked(plane * (available / strides[i] + 1));
        }
        return Filters(name, plane, groups, hasBias, (kernel, bias, firstGroup, groupCount) =>
        {
            var x = groupCount == groups ? input :
                input.narrow(1, firstGroup * shape[1], groupCount * shape[1]);
            if (layout == KernelLayout.OutputSpatialInput) kernel = kernel.permute(0, 3, 1, 2);
            return strides.Length switch
            {
                1 => nn.functional.conv1d(x, kernel, bias, strides[0], padding[0], dilation?[0] ?? 1, groupCount),
                2 => nn.functional.conv2d(x, kernel, bias, strides, padding, dilation, groupCount),
                _ => nn.functional.conv3d(x, kernel, bias, strides, padding, dilation, groupCount)
            };
        });
    }

    // OIW, OIHW, OHWI and OITHW have one contiguous row per output channel. Widen it
    // directly in the Torch buffer and reuse that buffer for all filter groups.
    // Running the existing spatial/temporal slabs inside this callback keeps a
    // large video filter on disk until needed and reads each coefficient once.
    internal Tensor Filters(string name, long plane, Func<Tensor, Tensor?, Tensor> apply) =>
        Filters(name, plane, 1, null, (kernel, bias, _, _) => apply(kernel, bias));

    private Tensor Filters(string name, long plane, long groups, bool? hasBias,
        Func<Tensor, Tensor?, long, long, Tensor> apply)
    {
        string key = name + ".weight";
        var slice = Describe(key);
        var bias = hasBias switch
        {
            true => this[name + ".bias"],
            false => null,
            null => Optional(name + ".bias")
        };
        if (!Streamed(slice)) return apply(this[key], bias, 0, groups);

        var dimensions = slice.Dimensions;
        if (plane < 1 || dimensions.Length is not (3 or 4 or 5) ||
            bias is not null && (bias.ndim != 1 || bias.size(0) != dimensions[0]))
            throw new InvalidDataException("Invalid convolution filter.");
        if (!_rows.TryGetValue(key, out var reader))
        {
            long columns = 1;
            foreach (long d in dimensions.AsSpan(1)) columns = checked(columns * d);
            _rows.Add(key, reader = new DenseMatrixRows(slice with { Dimensions = [dimensions[0], columns] }));
        }

        const int elements = PipelinePlanner.ConversionBufferBytes / sizeof(float);
        int group = FilterTile.Select(reader.Rows, reader.Columns, plane).Channels;
        int perGroup = checked((int)(reader.Rows / groups));
        // A tile either contains complete groups, or a subset of one group's
        // output rows. In the latter case its entire input group is reused.
        if (group > perGroup) group -= group % perGroup;
        int rowsPerRead = Math.Max(1, elements / reader.Columns);
        using var scope = NewDisposeScope();
        long[] shape = dimensions.ToArray();
        shape[0] = group;
        var buffer = CpuStorage.Parameter(shape, ScalarType.Float32, CPU);
        Tensor? result = null;
        for (int first = 0; first < reader.Rows;)
        {
            cancellation.ThrowIfCancellationRequested();
            using var batch = NewDisposeScope();
            int count = Math.Min(reader.Rows - first, group);
            if (count < perGroup) count = Math.Min(count, perGroup - first % perGroup);
            for (int offset = 0; offset < count;)
            {
                int rows = Math.Min(rowsPerRead, count - offset);
                using var target = buffer.narrow(0, offset, rows);
                reader.ReadRows(first + offset, rows, MemoryMarshal.Cast<byte, float>(target.bytes), cancellation);
                offset += rows;
            }
            var kernel = count == group ? buffer : buffer.narrow(0, 0, count);
            var part = apply(kernel, bias?.narrow(0, first, count), first / perGroup, Math.Max(1, count / perGroup));
            if (part.ndim < 2 || part.size(1) != count || part.numel() != checked(plane * count))
                throw new InvalidDataException("Convolution changed its expected output size.");
            if (count == reader.Rows) return part.MoveToOuterDisposeScope().MoveToOuterDisposeScope();
            if (result is null)
            {
                var output = part.shape;
                output[1] = reader.Rows;
                result = CpuStorage.Parameter(output, part.dtype, part.device).MoveToOuterDisposeScope();
            }
            result.narrow(1, first, count).copy_(part);
            first += count;
        }
        return result!.MoveToOuterDisposeScope();
    }
}
