using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class ScalarDispatcher
{
    // Tensor lists compare values. A key-only dictionary or any unrelated tensor must not
    // trigger a read of model data during specialization.
    internal void InspectTensorList(Frame f, nint target, nint args, nint kwargs, Dictionary<nint, int> parameters,
        ref TensorInspection[]? requirements)
    {
        if (!_functions.TryGetValue(target, out var schema) || !AtenOperations.IsTensorComparison(schema)) return;
        var inspect = requirements ??= new TensorInspection[parameters.Count];
        foreach (var input in schema.Inputs)
        {
            nint source = Frame.Count(args) > input.Position ? f.Item(args, input.Position) :
                Api.PyDict_GetItemString(kwargs, input.Name);
            if (source == 0) throw Invalid();
            if (input.Type == "Tensor")
            {
                Mark(source);
                continue;
            }

            var type = f.Type(source);
            // A preceding operation on a private list already registers its elements.
            if (type != _tuple && type != _list && type != _immutableList) continue;
            foreach (var member in f.Items(source, CollectionValue.Limit)) Mark(member);
        }

        void Mark(nint node)
        {
            if (!parameters.TryGetValue(node, out var parameter)) throw Invalid();
            inspect[parameter] |= TensorInspection.Element;
        }
    }
}
