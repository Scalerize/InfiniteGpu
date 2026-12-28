using Google.Protobuf;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Desktop.Services.Inference;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Onnx;

namespace InfiniteGPU.Inference.Worker;

/// <summary>Supply a private HWC buffer to ORT for each decoder. The original signed
/// graph, transport ports and compressed feeds remain the admission contract.</summary>
internal sealed class ImageDecoderInputs
{
    private sealed record Binding(string Source, string Pixels, DecodedPixels Format);
    private readonly List<Binding> _bindings = [];
    internal byte[] Executable { get; }

    internal ImageDecoderInputs(ImageDecoderPlan plan, long graphLimit)
    {
        var model = OnnxGraph.CreateHeader(plan.Model);
        var source = plan.Model.Graph;
        var names = new GraphNames(source, default);
        var graph = model.Graph = new GraphProto
        {
            Name = source.Name, DocString = source.DocString,
            Input = { source.Input }, Output = { source.Output }, ValueInfo = { source.ValueInfo },
            Initializer = { source.Initializer }, SparseInitializer = { source.SparseInitializer }
        };
        foreach (var node in source.Node)
        {
            if (!ImageDecoderPlan.Matches(node))
            {
                graph.Node.Add(node);
                continue;
            }

            var format = ImageDecoderPlan.Format(node);
            string pixels = names.Fresh("pixels");
            _bindings.Add(new(node.Input[0], pixels, format));
            var port = new TensorLayout(2, [0, 0, 0]).AsBoundary(pixels);
            port.Type.TensorType.Shape.Dim[2].DimValue = Channels(format);
            graph.Input.Add(port);
            graph.Node.Add(new NodeProto
            {
                Domain = node.Domain, Name = node.Name, OpType = "Identity",
                Input = { pixels }, Output = { node.Output }
            });
        }
        if (2L * model.CalculateSize() > graphLimit)
            throw new InsufficientMemoryException("The private image input graph exceeds the worker budget.");
        Executable = model.ToByteArray();
    }

    internal NamedOnnxValue[] Prepare(NamedOnnxValue[] feeds, ExecutionAdmission admission)
    {
        var original = feeds.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var prepared = new NamedOnnxValue[checked(feeds.Length + _bindings.Count)];
        feeds.CopyTo(prepared, 0);
        HashSet<string>? failed = null;
        int index = feeds.Length;
        foreach (var binding in _bindings)
        {
            var source = ((DenseTensor<byte>)original[binding.Source].Value).Buffer.Span;
            var size = ImageBounds.Encoded(source);
            byte[] data = size.Empty ? [] :
                ImageBounds.TryReadPixels(source, size, binding.Format, out var decoded) ? decoded :
                ImageDecoderRuntime.Decode(source, size, binding.Format);
            if (!size.Empty && data.Length == 0)
            {
                // A valid header need not have decodable contents. A zero-sized
                // result must still satisfy every downstream shape and budget.
                (failed ??= new(StringComparer.Ordinal)).Add(binding.Source);
                size = default;
            }
            prepared[index++] = NamedOnnxValue.CreateFromTensor(binding.Pixels,
                new DenseTensor<byte>(data, [size.Height, size.Width, Channels(binding.Format)]));
        }
        if (failed != null) admission.Verify(feeds, default, failed);
        return prepared;
    }

    private static int Channels(DecodedPixels format) => format == DecodedPixels.Grayscale ? 1 : 3;
}
