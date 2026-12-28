using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class AtenDispatcher
{
    // Tensor methods accept varargs, but the corresponding ATen schema consumes a single list.
    private void NormalizeNames(Frame f, string method, ref nint args, nint keywords,
        ref (string Name, string Overload)[] candidates)
    {
        if (Count(keywords) != 0 || Count(args) < 2) return;
        var values = f.Items(args, DimensionNames.MaximumRank + 2).ToArray();
        if (values.Length == 2 && (Sequence(f, values[1]) || method is "rename" or "rename_" && values[1] == _none))
            return;
        if (method == "align_to" && Array.IndexOf(values, _ellipsis) is > 0 and var gap)
        {
            if (values.Count(item => item == _ellipsis) != 1) throw Unsupported();
            var labels = values.Skip(1).Where(item => item != _ellipsis).ToArray();
            candidates = [("align_to", "ellipsis_idx")];
            args = f.Tuple([values[0], f.Tuple(labels), f.Integer(gap - 1)]);
            return;
        }
        args = f.Tuple([values[0], f.Tuple(values.AsSpan(1))]);
    }
}
