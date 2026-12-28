using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class FxCompiler
{
    private readonly nint _linearHalf, _linearPacket, _cellHalf, _cellPacket;

    private static (nint Packet,nint Default) HalfProducer(Frame f,nint ops,nint builtins,string name)
    {
        if (PyObject_IsTrue(f.Call(f.Attr(builtins,"hasattr"),ops,f.String(name))) != 1) return (0,0);
        nint packet = f.Attr(ops,name);
        return (packet,f.Attr(packet,"default"));
    }

    /// <summary>Capture two private FP16 linear packs per CellParamsBase.
    /// No ScriptObject is inspected, instantiated, placed in a cache or sent
    /// through the IPC boundary. Only the original matrix/bias slots survive.</summary>
    internal sealed class LayerParameters
    {
        private readonly Dictionary<nint,(int Weight,int Bias)> _matrices = [];
        private readonly Dictionary<nint,int[]> _layers = [];
        internal bool Consumed => _matrices.Count == 0 && _layers.Count == 0;

        internal void Capture(Frame f,nint node,nint args,int named,Dictionary<nint,int> slots,
            int inputs,bool pair)
        {
            if (named != 0 || Count(args) != 2 || Count(f.Attr(node,"users")) != 1) throw Unsupported();
            var first = f.Item(args,0);
            var second = f.Item(args,1);
            if (pair)
            {
                if (!_matrices.Remove(first,out var a) || !_matrices.Remove(second,out var b) ||
                    !_layers.TryAdd(node,[a.Weight,b.Weight,a.Bias,b.Bias])) throw Unsupported();
            }
            else
            {
                if (!slots.TryGetValue(first,out int w) || !slots.TryGetValue(second,out int b) ||
                    (uint)w >= inputs || (uint)b >= inputs || w == b || !_matrices.TryAdd(node,(w,b)))
                    throw Unsupported();
            }
        }

        internal int[] Consume(nint node) =>
            _layers.Remove(node,out var inputs) ? inputs : throw Unsupported();
    }
}
