using InfiniteGPU.Compute.Operators;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using TensorRegion = InfiniteGPU.Runtime.TensorRegion;

namespace InfiniteGPU.PythonBridge;

[Flags]
internal enum TensorInspection : ushort
{
    None = 0, Element = 1, Storage = 2, Negative = 4, Coalesced = 8, Predicate = 16, Unpinned = 32,
    Local = 64, Pin = 128, Autograd = 256, DispatchKeys = 512, Version = 1024, Retention = 2048,
    RequiresGradient = 4096
}

internal sealed partial class TensorProperties
{
    // One mask per placeholder in a deferred program. Never inspect a tensor
    // element merely because a different input has an item() consumer.
    internal TensorInspection[] Inspections(Frame frame, nint module, CancellationToken token,
        Action<nint>? observeFunction = null, ScalarDispatcher? dispatcher = null)
    {
        const int nodeLimit = TensorRegion.MaximumInputs + 2 * TensorRegion.MaximumSteps + 1;
        var parameters = new Dictionary<nint, int>();
        TensorInspection[]? result = null;
        foreach (nint node in frame.Items(frame.Attr(frame.Attr(module, "graph"), "nodes"), nodeLimit))
        {
            token.ThrowIfCancellationRequested();
            string kind = Frame.Name(frame.Attr(node, "op"));
            if (kind == "placeholder")
            {
                if (parameters.Count >= TensorRegion.MaximumInputs || result != null) throw Unsupported();
                parameters.Add(node, parameters.Count);
                continue;
            }
            if (kind is not ("call_function" or "call_method")) continue;
            var args = frame.Attr(node, "args");
            var kwargs = frame.Attr(node, "kwargs");
            var target = frame.Attr(node, "target");
            if (kind == "call_function")
            {
                observeFunction?.Invoke(target);
                dispatcher?.InspectTensorList(frame, target, args, kwargs, parameters, ref result);
                dispatcher?.InspectAttentionMask(frame, target, args, kwargs, parameters, ref result);
            }
            var schema = Identify(frame, kind, target, args, kwargs);
            if (schema == null || Formats.PyTorch.AtenOperations.PropertyKind(schema) is not { } property) continue;
            var read = Inspection(property);
            if (read == TensorInspection.None) continue;
            result ??= new TensorInspection[parameters.Count];
            foreach (var port in schema.Inputs)
            {
                if (port.Name == "dep_token" && TensorAssertions.ReturnsDependency(property)) continue;
                if (property == TensorProperty.LeftAligned && port.Position == 0) continue;
                nint argument = Frame.Count(args) > port.Position ? frame.Item(args, port.Position) :
                    Api.PyDict_GetItemString(kwargs, port.Name);
                if (argument == 0 && port.Name == "self") argument = Api.PyDict_GetItemString(kwargs, "input");
                if (!parameters.TryGetValue(argument, out int index)) throw Unsupported();
                result[index] |= TensorAssertions.Handles(property) && TensorAssertions.NeedsData(property, port.Name)
                    ? read | TensorInspection.Predicate : read;
            }
        }
        return result ?? [];
    }

    internal static TensorInspection Inspection(TensorProperty property) => property switch
    {
        TensorProperty.SameStorageView or TensorProperty.SameStorageElements => TensorInspection.Storage,
        TensorProperty.NegativeView => TensorInspection.Negative,
        TensorProperty.Coalesced => TensorInspection.Coalesced,
        TensorProperty.DeviceIndex or TensorProperty.CudnnAcceptable or TensorProperty.Distributed => TensorInspection.Local,
        TensorProperty.Pinned => TensorInspection.Local | TensorInspection.Pin,
        TensorProperty.RetainsGradient => TensorInspection.Local | TensorInspection.Retention,
        TensorProperty.OutputNumber or TensorProperty.Leaf => TensorInspection.Local | TensorInspection.Autograd,
        TensorProperty.Inference or TensorProperty.ZeroTensor => TensorInspection.Local | TensorInspection.DispatchKeys,
        TensorProperty.Version => TensorInspection.Local | TensorInspection.DispatchKeys | TensorInspection.Version,
        TensorProperty.AssertAsync or TensorProperty.AssertWithDependency => TensorInspection.Element | TensorInspection.Negative,
        TensorProperty.AssertMetadata or TensorProperty.AssertScalarWithDependency or
            TensorProperty.RangeWithDependency or TensorProperty.SizeWithDependency => TensorInspection.None,
        _ when TensorAssertions.Handles(property) => TensorInspection.Unpinned | TensorInspection.Negative,
        _ when TensorPredicates.Handles(property) => TensorInspection.Predicate,
        _ when TensorPredicates.ProjectsScalars(property) => TensorInspection.Predicate,
        _ when TensorMetadata.ReadsElement(property) => TensorInspection.Element,
        _ => TensorInspection.None
    };
}
