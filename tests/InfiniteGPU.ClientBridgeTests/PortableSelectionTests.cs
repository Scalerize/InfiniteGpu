using System.Buffers.Binary;
using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.MobileProvider;
using InfiniteGPU.Runtime;
using Region = InfiniteGPU.Runtime.TensorRegion;

internal sealed partial class PortableTensorTests
{
    private async Task CheckSelectionsAsync()
    {
        var vector = new TensorSpec(ScalarType.Float32, [4]);
        var nonzero = new Region([vector], [new(new DataSelection(OperationKind.NonZero), [0])], [1], 4096);
        var call = Frame(nonzero, [Floats(0, 0, 0, 0)]);
        var empty = await CheckCallAsync(call);
        Check(empty.OutputDimensions is [[1, 0]] && empty.Tensors is [{ Length: 0 }]);
        Check(empty.Attempts is [{ OutputBytes: 0 }]);
        var some = call with { Inputs = [Floats(0, -1, 0, 2)] };
        var selected = await CheckCallAsync(some);
        Check(selected.OutputDimensions is [[1, 2]] &&
            MemoryMarshal.Cast<byte, long>(selected.Tensors[0]).SequenceEqual([1L, 3L]));
        var id = Guid.NewGuid();
        var evidence = new KernelEvidence([], null);
        using var response = new MemoryStream();
        KernelWire.Respond(response, id, some, evidence, selected, default);
        byte[] frame = response.ToArray();
        const int shapeOffset = sizeof(int) + 16 + 1 + 3 * sizeof(long);
        foreach (long count in new[] { -1L, 0, 1, 5, long.MaxValue })
        {
            var corrupt = frame.ToArray();
            BinaryPrimitives.WriteInt64LittleEndian(corrupt.AsSpan(shapeOffset), count);
            Reject(() => KernelWire.ReadResult(new MemoryStream(corrupt), id, some, evidence, default));
        }
        Reject<EndOfStreamException>(() => KernelWire.ReadResult(
            new MemoryStream(frame[..^1]), id, some, evidence, default));
        Reject(() => some.ValidateResult(selected with { OutputDimensions = [[2, 1]] }, default));
        Reject(() => some.ValidateResult(selected with { OutputDimensions = [] }, default));

        var distinct = new Region([vector], [.. Enumerable.Range(0, 4)
            .Select(i => new RegionStep(new DataSelection(OperationKind.Unique, projection: i), [0]))],
            [1, 2, 3, 4], 4096);
        var unique = Frame(distinct, [Floats(7, 9, 9, 7)]);
        var projected = await CheckCallAsync(unique);
        Check(projected.OutputDimensions is [[2], [2], [4], [2]]);
        Reject(() => unique.ValidateResult(projected with
        {
            OutputDimensions = [[2], [1], [4], [2]],
            Tensors = projected.Tensors.SetItem(1, projected.Tensors[1][..8])
        }, default));

        var nms = new Region([new(ScalarType.Float32, [1, 2, 4]), new(ScalarType.Float32, [1, 1, 2]),
            new(ScalarType.Int64, [])], [new(new DataSelection(OperationKind.NonMaxSuppression,
            parameters: DetectionInputs.Limit), [0, 1, 2])], [3], 4096);
        var zero = Frame(nms, [Floats(0, 0, 1, 1, 2, 2, 3, 3), Floats(.25f, .5f), BitConverter.GetBytes(0L)]);
        var two = zero with { Inputs = [zero.Inputs[0], zero.Inputs[1], BitConverter.GetBytes(2L)] };
        var detections = await CheckCallAsync(two);
        Check(detections.OutputDimensions is [[2, 3]]);
        var none = await CheckCallAsync(zero);
        Check(none.OutputDimensions is [[0, 3]] && none.Tensors is [{ Length: 0 }]);
        Reject(() => zero.ValidateResult(detections, default));
        Report("PASS typed selections, readback of empty NPY headers, IPC extent bounds, correlated Unique and per-call NMS limit.");

        static byte[] Floats(params float[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
    }
}
