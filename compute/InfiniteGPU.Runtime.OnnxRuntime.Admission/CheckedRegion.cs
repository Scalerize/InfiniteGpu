using System.Runtime.InteropServices;
using Google.Protobuf;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using global::Onnx;

namespace InfiniteGPU.Runtime.OnnxRuntime.Admission;

/// <summary>Keep only the program and the input names or immutable model parameters.
/// Validation borrows the current ONNX buffers, without copying weights or retaining a feed.</summary>
internal sealed class CheckedRegion
{
    private readonly TensorRegion _program;
    private readonly Port[] _ports;
    private readonly record struct Port(string Name, TensorProto? Weight);

    internal CheckedRegion(TensorRegion program)
    {
        _program = program;
        _ports = new Port[program.InputCount];
        for (int i = 0; i < _ports.Length; ++i)
            _ports[i] = new Port(global::InfiniteGPU.Formats.Onnx.RegionModel.Name(i), null);
    }

    internal CheckedRegion(RegionBinding binding)
    {
        _program = binding.Program;
        _ports = binding.Inputs.Select(edge =>
            new Port(edge.Name, edge.Producer == TensorEdge.Weight ? edge.Dense : null)).ToArray();
    }

    internal bool Supports(IReadOnlyList<NamedOnnxValue> inputs, CancellationToken token)
    {
        try
        {
            _program.ValidateRegionInputs(new Frame(_ports, inputs), token);
            return true;
        }
        catch (NotSupportedException)
        {
            // A legal native representation may be outside the common program's domain.
            // Out-of-bounds indices, malformed data and cancellation must still propagate.
            return false;
        }
    }

    internal IRegionInputs? Borrow(IReadOnlyList<NamedOnnxValue> inputs)
    {
        for (int i = 0; i < inputs.Count; ++i)
            if (inputs[i].Value is not DenseTensor<float> { IsReversedStride: false }) return null;
        var frame = new Frame(_ports, inputs);
        for (int i = 0; i < frame.Count; ++i)
            if (frame[i].Length != _program.Values[i].Bytes)
                throw new InvalidDataException("A tensor does not match the admitted shape.");
        return frame;
    }

    private sealed class Frame(Port[] ports, IReadOnlyList<NamedOnnxValue> inputs) : IRegionInputs
    {
        public int Count => ports.Length;

        public ReadOnlySpan<byte> this[int slot]
        {
            get
            {
                var port = ports[slot];
                if (port.Weight != null) return Initializer(port.Weight);
                if (slot < inputs.Count && inputs[slot].Name == port.Name) return Buffer(inputs[slot]);
                // A caller can reorder named inputs between two executions of the same model.
                for (int i = 0; i < inputs.Count; ++i)
                    if (inputs[i].Name == port.Name) return Buffer(inputs[i]);
                throw new InvalidDataException("A checked ONNX input is missing.");
            }
        }

        private static ReadOnlySpan<byte> Initializer(TensorProto tensor)
        {
            if (!tensor.RawData.IsEmpty) return tensor.RawData.Span;
            // The parsed model owns these arrays for its entire life. A read-only view of its
            // packed numeric fields avoids serializing the same immutable data for each frame.
            return tensor.DataType switch
            {
                1 => MemoryMarshal.AsBytes(UnsafeCollectionOperations.AsSpan(tensor.FloatData)),
                6 => MemoryMarshal.AsBytes(UnsafeCollectionOperations.AsSpan(tensor.Int32Data)),
                7 => MemoryMarshal.AsBytes(UnsafeCollectionOperations.AsSpan(tensor.Int64Data)),
                _ => throw new NotSupportedException("This parameter requires native tensor decoding.")
            };
        }
    }

    // Only the buffers read by the region's constraints require contiguous storage.
    internal static ReadOnlySpan<byte> Buffer(NamedOnnxValue value) => value.Value switch
    {
        DenseTensor<float> { IsReversedStride: false } t => MemoryMarshal.AsBytes(t.Buffer.Span),
        DenseTensor<int> { IsReversedStride: false } t => MemoryMarshal.AsBytes(t.Buffer.Span),
        DenseTensor<long> { IsReversedStride: false } t => MemoryMarshal.AsBytes(t.Buffer.Span),
        DenseTensor<byte> { IsReversedStride: false } t => t.Buffer.Span,
        DenseTensor<sbyte> { IsReversedStride: false } t => MemoryMarshal.AsBytes(t.Buffer.Span),
        DenseTensor<bool> { IsReversedStride: false } t => MemoryMarshal.AsBytes(t.Buffer.Span),
        _ => throw new NotSupportedException("A checked feed must expose contiguous storage.")
    };
}
