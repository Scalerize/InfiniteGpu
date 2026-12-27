using System.Text;
using Google.Protobuf;
using InfiniteGPU.Desktop.Services;
using InfiniteGPU.Desktop.Services.Inference;
using InfiniteGPU.Desktop.Services.Isolation;
using InfiniteGPU.Desktop.Services.Partitioning;
using InfiniteGPU.PartitionTests;
using Microsoft.ML.OnnxRuntime;
using Onnx;

namespace InfiniteGPU.IsolationTests;

internal static partial class Program
{
    private static byte[] IdentityBytes(int opset)
    {
        var model = Graphs.Model("opaque-vector");
        model.OpsetImport[0].Version = opset;
        model.Graph.Input.Add(Graphs.Tensor("source", 2, "bytes"));
        model.Graph.Node.Add(Graphs.Op("Identity", ["source"], "copy"));
        model.Graph.Output.Add(Graphs.Tensor("copy", 2, "bytes"));
        return model.ToByteArray();
    }

    // Fixed stream length even when the dimensions change. The last case declares
    // a large raster but contains only a few bytes and must never reach the decoder.
    private static byte[] Ppm(int width, int height, byte offset = 0)
    {
        string header = FormattableString.Invariant($"P6\n{width:D4} {height:D4}\n255\n");
        return [.. Encoding.ASCII.GetBytes(header), .. Enumerable.Range(0, 18).Select(x => (byte)(x + offset))];
    }

    private static async Task VerifyImageGuards(InferenceWorkerPool pool, Guid task)
    {
        var input = Ppm(3, 2);
        var graph = ModelProto.Parser.ParseFrom(IdentityBytes(20));
        graph.Graph.Node[0] = Graphs.Op("ImageDecoder", ["source"], "decoded");
        graph.Graph.Output[0] = Graphs.Tensor("decoded", 2, "height", "width", 3);
        byte[] model = graph.ToByteArray();
        var feeds = new[] { Feed("source", input, input.Length) };

        RejectInput<NotSupportedException>(() => ModelInputs.ImagePorts(IdentityBytes(20), default));
        RejectInput<NotSupportedException>(() => Graphs.Compiler.Compile(model, feeds,
            ImageReservation, requestedStageCount: 1, microBatchCount: 2));
        RejectInput<InsufficientMemoryException>(() => ImageBounds.Encoded(Ppm(9999, 9999)));
        RejectInput<InsufficientMemoryException>(() =>
            new ExecutionAdmission(model, 1 << 19, 1024, default).Verify(feeds, default));
        RejectInput<NotSupportedException>(() => Graphs.Compiler.Compile(model,
            [Feed("source", input, 1, input.Length)], ImageReservation));
        RejectInput<NotSupportedException>(() => Graphs.Compiler.Compile(model,
            [Feed("source", new float[input.Length], input.Length)], ImageReservation));

        var mutated = graph.Clone();
        mutated.Graph.Node[0].Attribute.Add(new AttributeProto
        {
            Name = "pixel_format", Type = AttributeProto.Types.AttributeType.String, S = ByteString.CopyFromUtf8("RGBA")
        });
        RejectInput<NotSupportedException>(() => Graphs.Compiler.Compile(mutated.ToByteArray(), feeds, ImageReservation));
        mutated = graph.Clone();
        mutated.OpsetImport[0].Version = 19;
        RejectInput<NotSupportedException>(() => Graphs.Compiler.Compile(mutated.ToByteArray(), feeds, ImageReservation));
        mutated = graph.Clone();
        mutated.Graph.Node[0].Input[0] = "indirect";
        mutated.Graph.Node.Insert(0, Graphs.Op("Identity", ["source"], "indirect"));
        RejectInput<NotSupportedException>(() => Graphs.Compiler.Compile(mutated.ToByteArray(), feeds, ImageReservation));
        mutated = graph.Clone();
        mutated.Graph.Output[0] = Graphs.Tensor("decoded", 2, 1, 1, 3);
        RejectInput<ArgumentException>(() => Graphs.Compiler.Compile(mutated.ToByteArray(), feeds, ImageReservation));

        Task<OnnxInferenceResult> Run(byte[] stream, WorkerDevice? device = null) =>
            pool.ExecuteAsync(model, [Feed("source", stream, stream.Length)], task, null, device ?? WorkerDevice.Cpu,
                ImageReservation, default);

        var first = await Run(input);
        Compare(first, "decoded", [2, 3, 3], input[^18..]);
        int previous = pool.ActiveId!.Value, hits = pool.Reuses;
        byte[] swapped = Ppm(2, 3, 21);
        var second = await Run(swapped);
        Compare(second, "decoded", [3, 2, 3], swapped[^18..]);
        var changed = Ppm(2, 3, 73);
        Compare(await Run(changed), "decoded", [3, 2, 3], changed[^18..]);
        Check(pool.ActiveId == previous && pool.Reuses == hits + 2, "Image shape was not checked in a reused worker.");
        Compare(await Run([1, 2, 3]), "decoded", [0, 0, 3], []);
        Compare(await Run(input[..^18]), "decoded", [0, 0, 3], []);
        Compare(await Run(input), "decoded", [2, 3, 3], input[^18..]);
        Check(pool.ActiveId == previous, "An empty image prevented worker reuse.");

        int starts = pool.Starts;
        await Reject<InsufficientMemoryException>(() => Run(Ppm(1024, 1024)));
        Check(pool.ActiveId == null && pool.Starts == starts, "A stale compressed-image allocation was reused.");
        var required = new WorkerDevice(DeviceKind.Gpu, true, Index: 0, Luid: 1, Vendor: 0x10de);
        await Reject<NotSupportedException>(() => Run(input, required));
        Check(pool.ActiveId == null, "CPU image decoding claimed a required accelerator.");
        Console.WriteLine("PASS explicit uint8 streams, malformed images, placement, cache revalidation and bounded decode.");
    }

    private static void RejectInput<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name} from the image planner.");
    }
}
