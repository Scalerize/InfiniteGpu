using System.Runtime.InteropServices;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge.CPython;

internal sealed class Tensors(Frame frame, nint torch)
{
    private readonly nint _float32 = frame.Attr(torch, "float32");
    private readonly nint _float64 = frame.Attr(torch, "float64");
    private readonly nint _float16 = frame.Attr(torch, "float16");
    private readonly nint _bfloat16 = frame.Attr(torch, "bfloat16");
    private readonly nint _float8 = frame.Attr(torch, "float8_e4m3fn");
    private readonly nint _int16 = frame.Attr(torch, "int16");
    private readonly nint _boolean = frame.Attr(torch, "bool");
    private readonly nint _int64 = frame.Attr(torch, "int64");
    private readonly nint _uint64 = frame.Attr(torch, "uint64");
    private readonly nint _coo = frame.Attr(torch, "sparse_coo");
    private readonly nint _strided = frame.Attr(torch, "strided");
    private readonly nint _int32 = frame.Attr(torch, "int32");
    private readonly nint _complex64 = frame.Attr(torch, "complex64");
    private readonly nint _int8 = frame.Attr(torch, "int8");
    private readonly nint _uint8 = frame.Attr(torch, "uint8");
    private readonly nint _qint8 = frame.Attr(torch, "qint8");
    private readonly nint _quint8 = frame.Attr(torch, "quint8");
    private readonly nint _affine = frame.Attr(torch, "per_tensor_affine");
    private readonly nint _perChannel = frame.Attr(torch, "per_channel_affine");
    private readonly nint _tensor = frame.Attr(torch, "Tensor");
    private readonly nint _parameter = frame.Attr(frame.Attr(torch, "nn"), "Parameter");

    internal bool IsTensor(nint value)
    {
        nint type = frame.Type(value);
        return type == _tensor || type == _parameter;
    }

    internal FxElementType Element(nint dtype) =>
        dtype == _float32 ? FxElementType.Float32 :
            dtype == _float64 ? FxElementType.Float64 :
            dtype == _float16 ? FxElementType.Float16 : dtype == _bfloat16 ? FxElementType.BFloat16 :
            dtype == _float8 ? FxElementType.Float8E4M3FN :
            dtype == _int16 ? FxElementType.Int16 :
            dtype == _boolean ? FxElementType.Bool : dtype == _int64 ? FxElementType.Int64 :
            dtype == _uint64 ? FxElementType.UInt64 : dtype == _int32 ? FxElementType.Int32 :
            dtype == _complex64 ? FxElementType.Complex64 : dtype == _int8 ? FxElementType.Int8 :
            dtype == _uint8 ? FxElementType.UInt8 : dtype == _qint8 ? FxElementType.QInt8 :
            dtype == _quint8 ? FxElementType.QUInt8 :
            throw new NotSupportedException("Unsupported FX dtype.");

    private (FxElementType Type, int[] Shape, int? ChannelAxis) Describe(nint tensor)
    {
        // Read actual tensor metadata, never a proxy, subclass or dynamo example.
        if (!IsTensor(tensor) || Frame.Name(frame.Attr(frame.Attr(tensor, "device"), "type")) != "cpu")
            throw new NotSupportedException("Expected a CPU tensor.");
        var element = Element(frame.Attr(tensor, "dtype"));
        int? channelAxis = null;
        if (element is FxElementType.QInt8 or FxElementType.QUInt8)
        {
            nint scheme = frame.Invoke(tensor, "qscheme");
            if (scheme == _perChannel) channelAxis = Frame.Int32(frame.Invoke(tensor, "q_per_channel_axis"));
            else if (scheme != _affine) throw new NotSupportedException("Expected affine integer quantization.");
        }
        var shape = frame.Items(frame.Attr(tensor, "shape"), 8).Select(Frame.Int32).ToArray();
        return (element, shape, channelAxis);
    }

    internal TensorMetadata Metadata(nint tensor, TensorInspection inspect = TensorInspection.None,
        Dictionary<nint, int>? storage = null)
    {
        var (type, shape, axis) = Describe(tensor);
        var layout = frame.Attr(tensor, "layout");
        if (inspect.HasFlag(TensorInspection.Unpinned) &&
            (layout != _strided || Flag(frame.Invoke(tensor, "is_pinned"))))
            throw new NotSupportedException("Tensor assertions require unpinned strided CPU inputs.");
        if (layout == _coo && type == FxElementType.Float32)
        {
            var coordinates = frame.Invoke(tensor, "_indices");
            var values = frame.Invoke(tensor, "_values");
            if (frame.Attr(coordinates, "dtype") != _int64 || frame.Attr(values, "dtype") != _float32)
                throw new NotSupportedException("Expected a CPU coordinate tensor.");
            return TensorMetadata.Coordinate(FxTensor.Specification(type, shape, axis),
                frame.Items(frame.Attr(coordinates, "shape"), 2).Select(Frame.Int64).ToArray(),
                frame.Items(frame.Attr(values, "shape"), 9).Select(Frame.Int64).ToArray(),
                inspect.HasFlag(TensorInspection.Coalesced) ? Flag(frame.Invoke(tensor, "is_coalesced")) : null);
        }
        if (layout != _strided) throw new NotSupportedException("Unsupported FX storage layout.");
        var strides = frame.Items(frame.Invoke(tensor, "stride"), 8).Select(Frame.Int64).ToArray();
        long offset = Frame.Int64(frame.Invoke(tensor, "storage_offset"));
        bool conjugated = type == FxElementType.Complex64 && PyObject_IsTrue(frame.Invoke(tensor, "is_conj")) switch
        {
            0 => false, 1 => true, _ => throw Frame.Failed()
        };
        var spec = FxTensor.Specification(type, shape, axis);
        bool read = inspect.HasFlag(TensorInspection.Element);
        bool negative = (read || inspect.HasFlag(TensorInspection.Negative) || inspect.HasFlag(TensorInspection.Predicate)) &&
            Flag(frame.Invoke(tensor, "is_neg"));
        int? group = null;
        long? length = null;
        if (inspect.HasFlag(TensorInspection.Storage))
        {
            if (storage == null || spec.IsAffineQuantized) throw new NotSupportedException("Unsupported tensor storage.");
            // The local frame retains every storage wrapper until this call returns.
            nint handle = frame.Invoke(tensor, "untyped_storage");
            storage.TryAdd(handle, storage.Count);
            group = storage[handle];
            length = Frame.Int64(frame.Invoke(handle, "nbytes"));
        }
        ReadOnlySpan<byte> payload = default;
        if (read)
        {
            if (shape.Any(size => size != 1) || spec.IsAffineQuantized || negative || conjugated ||
                Flag(frame.Attr(tensor, "requires_grad")))
                throw new NotSupportedException("Expected one independent tensor element.");
            int budget = sizeof(double);
            payload = Read(tensor, ref budget).Data;
        }
        return new(spec, strides, offset, conjugated,
            axis is null && type is FxElementType.QInt8 or FxElementType.QUInt8 ? Parameters(tensor, type) : null,
            negative, payload, group, length)
        {
            Status = inspect.HasFlag(TensorInspection.Local) ? Status() : null
        };

        TensorStatus Status()
        {
            // Describe already verified exact tensor classes and device, and only strided
            // tensors reach this point. A zero-valued tensor need not carry the ZeroTensor key.
            bool? inference = null, zero = null;
            if (inspect.HasFlag(TensorInspection.DispatchKeys))
            {
                var core = frame.Attr(torch, "_C");
                var keys = frame.Invoke(core, "_dispatch_keys", tensor);
                var key = frame.Attr(core, "DispatchKey");
                bool Has(string name) => Flag(frame.Invoke(keys, "has", frame.Attr(key, name)));
                inference = !Has("ADInplaceOrView");
                zero = Has("ZeroTensor");
            }
            if (inspect.HasFlag(TensorInspection.Version) && inference != false)
                throw new NotSupportedException("An inference tensor has no observable version.");
            bool autograd = inspect.HasFlag(TensorInspection.Autograd);
            return new(
                inspect.HasFlag(TensorInspection.Pin) ? Flag(frame.Invoke(tensor, "is_pinned")) : null,
                autograd ? frame.Attr(tensor, "grad_fn") == frame.Attr(frame.Import("builtins"), "None") : null,
                inference, zero,
                autograd ? Frame.Int64(frame.Attr(tensor, "output_nr")) : null,
                inspect.HasFlag(TensorInspection.Version) ? Frame.Int64(frame.Attr(tensor, "_version")) : null,
                inspect.HasFlag(TensorInspection.Retention) ? Flag(frame.Attr(tensor, "retains_grad")) : null,
                inspect.HasFlag(TensorInspection.RequiresGradient) ? Flag(frame.Attr(tensor, "requires_grad")) : null);
        }

        static bool Flag(nint value) => PyObject_IsTrue(value) switch
        {
            0 => false, 1 => true, _ => throw Frame.Failed()
        };
    }

    private AffineParameters Parameters(nint tensor, FxElementType type) =>
        new(PyFloat_AsDouble(frame.Invoke(tensor, "q_scale")), Frame.Int64(frame.Invoke(tensor, "q_zero_point")),
            type == FxElementType.QInt8);

    internal FxTensor Read(nint tensor, ref int remaining)
    {
        var (element, shape, axis) = Describe(tensor);
        if (frame.Attr(tensor, "layout") != _strided)
            throw new NotSupportedException("Expected strided storage for tensor data.");
        var bytes = FxTensor.ByteCount(element, shape, axis);
        if (bytes > remaining) throw new InvalidDataException("FX input budget exceeded.");
        if (PyObject_IsTrue(frame.Invoke(tensor, "is_contiguous")) != 1)
        {
            // A scaled product can supply a column-major right matrix.
            if (element != FxElementType.Float8E4M3FN || shape.Length is not (2 or 3) ||
                PyObject_IsTrue(frame.Invoke(frame.Invoke(tensor, "transpose", frame.Integer(-1),
                    frame.Integer(-2)), "is_contiguous")) != 1)
                throw new NotSupportedException("Expected a dense CPU tensor.");
            tensor = frame.Invoke(tensor, "contiguous");
        }
        remaining -= bytes;
        var buffer = new byte[bytes];
        int offset = 0;
        if (element is FxElementType.QInt8 or FxElementType.QUInt8)
        {
            if (axis is int channel)
            {
                int count = shape[channel];
                var scales = ParameterVector(tensor, "q_per_channel_scales", _float64, count);
                var zeros = ParameterVector(tensor, "q_per_channel_zero_points", _int64, count);
                for (int c = 0; c < count; ++c)
                {
                    new AffineParameters(BitConverter.Int64BitsToDouble(Marshal.ReadInt64(scales, c * sizeof(double))),
                        Marshal.ReadInt64(zeros, c * sizeof(long)), element == FxElementType.QInt8).Write(buffer.AsSpan(offset));
                    offset += AffineParameters.PrefixBytes;
                }
            }
            else
            {
                Parameters(tensor, element).Write(buffer);
                offset = AffineParameters.PrefixBytes;
            }
            tensor = frame.Invoke(tensor, "int_repr");
        }
        // NumPy lacks native BF16 and E4M3FN. Read the stored bytes without
        // widening, which would lose signed zeros and NaN payloads.
        if (element is FxElementType.Float16 or FxElementType.BFloat16 or FxElementType.Float8E4M3FN)
            tensor = frame.Invoke(frame.Invoke(tensor, "reshape", frame.Integer(-1)), "view", _uint8);
        var array = frame.Invoke(frame.Invoke(tensor, "detach"), "numpy");
        var payload = frame.Invoke(array, "tobytes");
        if (PyBytes_AsStringAndSize(payload, out var data, out var size) != 0) throw Frame.Failed();
        if (size != bytes - offset) throw new InvalidDataException("FX tensor size mismatch.");
        Marshal.Copy(data, buffer, offset, bytes - offset);
        return new FxTensor(element, shape, buffer) { ChannelAxis = axis };
    }

    // The local frame retains the Python bytes objects for the entire read.
    private nint ParameterVector(nint tensor, string name, nint dtype, int count)
    {
        var vector = frame.Invoke(tensor, name);
        if (!IsTensor(vector) || frame.Attr(vector, "dtype") != dtype ||
            frame.Items(frame.Attr(vector, "shape"), 1).Select(Frame.Int32).ToArray() is not [var n] || n != count)
            throw new InvalidDataException("Incorrect affine channel vector.");
        var payload = frame.Invoke(frame.Invoke(vector, "numpy"), "tobytes");
        if (PyBytes_AsStringAndSize(payload, out var address, out var size) != 0) throw Frame.Failed();
        if (size != count * sizeof(long)) throw new InvalidDataException("Incorrect channel vector size.");
        return address;
    }

    // autograd expects one position per argument. Frozen labels, indices and masks have no
    // derivative, so return None locally and never transmit a dummy tensor.
    internal nint Gradients(ReadOnlySpan<FxTensor> inputs, IReadOnlyList<FxTensor> gradients,
        IReadOnlySet<int>? frozen = null)
    {
        var ports = new nint[inputs.Length];
        int next = 0;
        for (int i = 0; i < ports.Length; ++i)
        {
            if (inputs[i].Type is FxElementType.Int64 or FxElementType.UInt64 or FxElementType.Int32 or FxElementType.Bool || frozen?.Contains(i) == true)
            {
                ports[i] = frame.Attr(frame.Import("builtins"), "None");
                continue;
            }
            if (inputs[i].Type != FxElementType.Float32 || next >= gradients.Count ||
                gradients[next].Type != FxElementType.Float32 ||
                !gradients[next].Shape.AsSpan().SequenceEqual(inputs[i].Shape))
                throw new InvalidDataException("Incorrect FX input gradient.");
            ports[i] = Write(gradients[next++]);
        }
        if (next != gradients.Count) throw new InvalidDataException("Unexpected FX input gradient.");
        return frame.Tuple(ports);
    }

    internal nint WriteWeights(IReadOnlyList<FxTensor> outputs)
    {
        if (outputs is not [{ Type: FxElementType.QInt8, Shape: [var rows, _] } codes,
            { Type: FxElementType.Int32, Shape: [var offsets] }] || rows != offsets)
            throw new InvalidDataException("Invalid quantized weight projections.");
        var metadata = AffineParameters.Read(codes.Data, signed: true);
        var storage = new FxTensor(FxElementType.Int8, codes.Shape, codes.Data[AffineParameters.PrefixBytes..]);
        return frame.Tuple([Write(storage), Write(outputs[1]),
            frame.Own(PyFloat_FromDouble(metadata.Scale)), frame.Integer(metadata.ZeroPoint)]);
    }

    internal nint Write(FxTensor tensor)
    {
        tensor.ValidateResult();
        if (tensor.Data.Length == 0)
        {
            nint dtype = tensor.Type switch
            {
                FxElementType.Float32 => _float32,
                FxElementType.Int64 => _int64,
                FxElementType.UInt64 => _uint64,
                FxElementType.Bool => _boolean,
                _ => throw new InvalidDataException("Unknown empty FX dtype.")
            };
            // frombuffer rejects an empty buffer. This creates only the result
            // metadata without reading or manufacturing a single element.
            return frame.CallNamed(frame.Attr(torch, "empty"), frame.Tuple(Array.ConvertAll(tensor.Shape, frame.Integer)),
                ("dtype", dtype), ("device", frame.String("cpu")));
        }
        if (tensor.SequenceMajor)
        {
            if (tensor.Type != FxElementType.Float32 || tensor.Shape.Length is not (3 or 4))
                throw new InvalidDataException("Incorrect attention layout.");
            // PyTorch transposes its [B,T,H,D] gradient buffers and [B,T,H]
            // log normalizers. Reconstruct the strides without changing wire layout.
            int batch = tensor.Shape[0], heads = tensor.Shape[1], length = tensor.Shape[2];
            int width = tensor.Shape.Length == 4 ? tensor.Shape[3] : 1;
            var storage = new byte[tensor.Data.Length];
            int block = checked(width * sizeof(float));
            for (int b = 0; b < batch; ++b)
            for (int t = 0; t < length; ++t)
            for (int h = 0; h < heads; ++h)
                tensor.Data.AsSpan(((b * heads + h) * length + t) * block, block)
                    .CopyTo(storage.AsSpan(((b * length + t) * heads + h) * block));
            int[] dimensions = [batch, length, heads, .. tensor.Shape.AsSpan(3)];
            var buffer = frame.CallNamed(frame.Attr(torch, "frombuffer"), frame.Bytes(storage), ("dtype", _float32));
            var result = frame.Invoke(buffer, "reshape", frame.Tuple(Array.ConvertAll(dimensions, frame.Integer)));
            return frame.Invoke(result, "transpose", frame.Integer(1), frame.Integer(2));
        }
        if (tensor.CoordinateRows)
        {
            if (tensor.Type != FxElementType.Int64 || tensor.Shape is not [var rows, var rank] || rank > 8)
                throw new InvalidDataException("Incorrect coordinate layout.");
            // Keep PyTorch's transposed stride convention. The serialized
            // row-major array is immutable and the native tensor owns a copy.
            var columns = new byte[tensor.Data.Length];
            var values = MemoryMarshal.Cast<byte, long>(tensor.Data);
            var transposed = MemoryMarshal.Cast<byte, long>(columns);
            for (int d = 0; d < rank; ++d)
                for (int row = 0; row < rows; ++row)
                    transposed[d * rows + row] = values[row * rank + d];
            var flat = frame.CallNamed(frame.Attr(torch, "frombuffer"), frame.Bytes(columns), ("dtype", _int64));
            var matrix = frame.Invoke(flat, "reshape", frame.Tuple([frame.Integer(rank), frame.Integer(rows)]));
            return frame.Invoke(matrix, "transpose", frame.Integer(0), frame.Integer(1));
        }
        // frombuffer retains the Python bytearray, so Python never points into the managed heap.
        bool encoded = tensor.Type is FxElementType.QInt8 or FxElementType.QUInt8;
        int count = tensor.ChannelAxis is int axis ? tensor.Shape[axis] : encoded ? 1 : 0;
        var raw = tensor.Data.AsSpan(count * AffineParameters.PrefixBytes);
        var value = frame.CallNamed(frame.Attr(torch, "frombuffer"), frame.Bytes(raw),
            ("dtype", tensor.Type switch
            {
                FxElementType.Float32 => _float32, FxElementType.Bool => _boolean,
                FxElementType.Float64 => _float64,
                FxElementType.Int16 => _int16,
                FxElementType.Float16 or FxElementType.BFloat16 or FxElementType.Float8E4M3FN => _uint8,
                FxElementType.Int32 => _int32, FxElementType.Int64 => _int64,
            FxElementType.UInt64 => _uint64,
                FxElementType.Complex64 => _complex64,
                FxElementType.Int8 or FxElementType.QInt8 => _int8,
                FxElementType.UInt8 or FxElementType.QUInt8 => _uint8,
                _ => throw new InvalidDataException("Unknown FX dtype.")
            }));
        if (tensor.Type is FxElementType.Float16 or FxElementType.BFloat16 or FxElementType.Float8E4M3FN)
            value = frame.Invoke(value, "view", tensor.Type == FxElementType.Float16 ? _float16 :
                tensor.Type == FxElementType.BFloat16 ? _bfloat16 : _float8);
        var reshaped = frame.Invoke(value, "reshape", frame.Tuple(Array.ConvertAll(tensor.Shape, frame.Integer)));
        if (tensor.Type == FxElementType.Int16)
        {
            // The CUTLASS producer returns a view of [columns / 32, rows, 2].
            // Restore its actual public strides at the Python boundary.
            if (tensor.Shape is not [> 0, 2, > 0]) throw new InvalidDataException("Invalid CUTLASS metadata.");
            var panel = frame.Invoke(reshaped, "permute", frame.Integer(2), frame.Integer(0), frame.Integer(1));
            return frame.Invoke(frame.Invoke(panel, "contiguous"), "permute", frame.Integer(1), frame.Integer(2), frame.Integer(0));
        }
        if (!encoded) return reshaped;
        if (tensor.ChannelAxis is int channel)
        {
            var vector = new byte[count * sizeof(double)];
            nint ParametersAt(int offset, nint type)
            {
                for (int c = 0; c < count; ++c)
                    tensor.Data.AsSpan(c * AffineParameters.PrefixBytes + offset, sizeof(long))
                        .CopyTo(vector.AsSpan(c * sizeof(long)));
                return frame.CallNamed(frame.Attr(torch, "frombuffer"), frame.Bytes(vector), ("dtype", type));
            }
            return frame.Invoke(torch, "_make_per_channel_quantized_tensor", reshaped,
                ParametersAt(0, _float64), ParametersAt(sizeof(double), _int64), frame.Integer(channel));
        }
        var parameters = AffineParameters.Read(tensor.Data, tensor.Type == FxElementType.QInt8);
        return frame.Invoke(torch, "_make_per_tensor_quantized_tensor", reshaped,
            frame.Own(PyFloat_FromDouble(parameters.Scale)), frame.Integer(parameters.ZeroPoint));
    }
}
