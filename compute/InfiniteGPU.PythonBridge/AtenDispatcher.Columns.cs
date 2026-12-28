using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class AtenDispatcher
{
    private FxStep ReadColumns(Frame frame, bool fold, nint args, nint kwargs, Dictionary<nint, int> slots)
    {
        Span<nint> values = stackalloc nint[6];
        if (fold)
            Arguments(frame, args, kwargs, ["input", "output_size", "kernel_size", "dilation", "padding", "stride"], values);
        else
            Arguments(frame, args, kwargs, ["input", "kernel_size", "dilation", "padding", "stride"], values[..5]);
        if (!slots.TryGetValue(values[0], out int input)) throw Unsupported();
        int next = 1;
        var attributes = new List<AtenArgument>();
        if (fold) attributes.Add(Pair("output_size", values[next++]));
        attributes.Add(Pair("kernel_size", values[next++]));
        attributes.Add(Pair("dilation", values[next++], 1));
        attributes.Add(Pair("padding", values[next++], 0));
        attributes.Add(Pair("stride", values[next], 1));
        return new(FxOp.Aten, input, Call: new(fold ? "col2im" : "im2col", "", [input], new([.. attributes])));

        AtenIntegers Pair(string name, nint argument, long? fallback = null)
        {
            if (argument == 0) return fallback is long n ? new(name, [n, n]) : throw Unsupported();
            if (frame.Type(argument) == _integer)
            {
                int scalar = Int32(argument);
                return new(name, [scalar, scalar]);
            }
            if (!Sequence(frame, argument)) throw Unsupported();
            var pair = frame.Items(argument, 2).ToArray();
            if (pair.Length != 2 || pair.Any(part => frame.Type(part) != _integer)) throw Unsupported();
            return new(name, [Int32(pair[0]), Int32(pair[1])]);
        }
    }
}
