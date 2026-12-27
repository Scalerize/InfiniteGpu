using System.Runtime.InteropServices;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge.CPython;

internal sealed class Tensors(Frame frame, nint torch)
{
    private readonly nint _float32 = frame.Attr(torch, "float32");
    private readonly nint _boolean = frame.Attr(torch, "bool");
    private readonly nint _tensor = frame.Attr(torch, "Tensor");
    private readonly nint _parameter = frame.Attr(frame.Attr(torch, "nn"), "Parameter");

    internal FxTensor Read(nint tensor, ref int remaining)
    {
        // Exact types exclude FakeTensor, proxy and user tensor subclasses.
        var type = frame.Type(tensor);
        if (type != _tensor && type != _parameter ||
            Frame.Name(frame.Attr(frame.Attr(tensor, "device"), "type")) != "cpu" ||
            PyObject_IsTrue(frame.Invoke(tensor, "is_contiguous")) != 1)
            throw new NotSupportedException("Expected a dense CPU tensor.");
        var dtype = frame.Attr(tensor, "dtype");
        var element = dtype == _float32 ? FxElementType.Float32 :
            dtype == _boolean ? FxElementType.Bool : throw new NotSupportedException("Unsupported FX dtype.");
        var shape = frame.Items(frame.Attr(tensor, "shape"), 8).Select(Frame.Int32).ToArray();
        var bytes = FxTensor.ByteCount(element, shape);
        if (bytes > remaining) throw new InvalidDataException("FX input budget exceeded.");
        remaining -= bytes;
        var array = frame.Invoke(frame.Invoke(tensor, "detach"), "numpy");
        var payload = frame.Invoke(array, "tobytes");
        if (PyBytes_AsStringAndSize(payload, out var data, out var size) != 0) throw Frame.Failed();
        if (size != bytes) throw new InvalidDataException("FX tensor size mismatch.");
        var buffer = new byte[bytes];
        Marshal.Copy(data, buffer, 0, bytes);
        return new FxTensor(element, shape, buffer);
    }

    internal unsafe nint Write(FxTensor tensor)
    {
        tensor.Validate();
        // frombuffer retains the Python bytearray, so Python never points into the managed heap.
        nint storage;
        fixed (byte* bytes = tensor.Data)
            storage = frame.Own(PyByteArray_FromStringAndSize(bytes, tensor.Data.Length));
        var value = frame.CallNamed(frame.Attr(torch, "frombuffer"), storage,
            ("dtype", tensor.Type == FxElementType.Float32 ? _float32 : _boolean));
        return frame.Invoke(value, "reshape", frame.Tuple(Array.ConvertAll(tensor.Shape, frame.Integer)));
    }
}
