using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class ScalarDispatcher
{
    private readonly nint _operatorEqual, _operatorDifferent, _enumType, _baseEqual, _baseDifferent;
    private readonly nint _futureClass, _futureBase, _futureDone, _futureValue, _wait;

    // Arguments are constants owned by this sender. Never serialize a Future,
    // execute user equality, or block the graph thread on an unfinished job.
    private nint LocalValue(Frame f, ModelQuery query, nint args, nint kwargs)
    {
        if (Frame.Count(kwargs) != 0) throw Invalid();
        if (query == ModelQuery.CompletedFuture)
        {
            if (Frame.Count(args) != 1) throw Invalid();
            var future = f.Item(args, 0);
            var type = f.Type(future);
            if ((type != _futureBase && type != _futureClass) || Frame.Int64(f.Call(_futureDone, future)) != 1)
                throw Invalid();
            // The wrapper reports exceptional completions as an Exception object.
            var result = f.Call(_futureValue, future);
            if (f.Type(result) != _integer) throw Invalid();
            return WriteQuery(f, ModelQueries.Evaluate(query,
                [QueryValue.Boolean(true), QueryValue.Integer(Frame.Int64(result))]));
        }
        if (Frame.Count(args) != 2) throw Invalid();
        var a = f.Item(args, 0);
        var b = f.Item(args, 1);
        var x = f.Type(a);
        var y = f.Type(b);
        if (!Canonical(x) || !Canonical(y)) throw Invalid();
        return WriteQuery(f, ModelQueries.Evaluate(query,
            [new([0L, 0L]), new([x == y ? 0L : 1L, a == b ? 0L : 1L])]));

        bool Canonical(nint type) => f.Type(type) == _enumType &&
            f.Attr(type, "__eq__") == _baseEqual && f.Attr(type, "__ne__") == _baseDifferent;
    }
}
