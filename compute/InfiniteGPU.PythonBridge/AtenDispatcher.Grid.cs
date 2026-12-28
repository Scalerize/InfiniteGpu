using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class AtenDispatcher
{
    private FxStep ReadGrid(Frame frame, bool affine, nint args, nint kwargs, Dictionary<nint, int> slots)
    {
        Span<nint> values = stackalloc nint[5];
        if (affine)
            Arguments(frame, args, kwargs, ["theta", "size", "align_corners"], values[..3]);
        else
            Arguments(frame, args, kwargs, ["input", "grid", "mode", "padding_mode", "align_corners"], values);
        if (!slots.TryGetValue(values[0], out int input)) throw Unsupported();
        var alignment = values[affine ? 2 : 4];
        bool aligned = alignment != 0 && alignment != _none &&
            (frame.Type(alignment) == _boolean ? PyObject_IsTrue(alignment) == 1 : throw Unsupported());
        var flag = new AtenFlag("align_corners", aligned);
        if (affine)
        {
            if (values[1] == 0 || !Sequence(frame, values[1])) throw Unsupported();
            var size = frame.Items(values[1], 5).ToArray();
            if (size.Length is not (4 or 5) || size.Any(value => frame.Type(value) != _integer)) throw Unsupported();
            var dimensions = new AtenIntegers("size", Array.ConvertAll(size, v => (long)Int32(v)));
            return new(FxOp.Aten, input, Call: new("affine_grid_generator", "", [input], new(dimensions, flag)));
        }

        if (!slots.TryGetValue(values[1], out int coordinates)) throw Unsupported();
        if (values[2] != 0 && frame.Type(values[2]) != _str || values[3] != 0 && frame.Type(values[3]) != _str)
            throw Unsupported();
        int interpolation = (values[2] == 0 ? "bilinear" : Name(values[2])) switch
        {
            "bilinear" => 0, "nearest" => 1, "bicubic" => 2, _ => throw Unsupported()
        };
        int padding = (values[3] == 0 ? "zeros" : Name(values[3])) switch
        {
            "zeros" => 0, "border" => 1, "reflection" => 2, _ => throw Unsupported()
        };
        return new(FxOp.Aten, input, Call: new("grid_sampler", "", [input, coordinates],
            new(new AtenInteger("interpolation_mode", interpolation), new AtenInteger("padding_mode", padding), flag)));
    }
}
