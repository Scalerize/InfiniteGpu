using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class AtenDispatcher
{
    internal nint CheckInputs(Frame f, LibrarySchema schema, nint args, nint kwargs,
        IReadOnlyDictionary<nint, TensorMetadata> layouts, PredicateInputs? predicates, CancellationToken token)
    {
        if (AtenOperations.PropertyKind(schema) is not { } guard || !TensorAssertions.Handles(guard))
            throw Unsupported();
        int count = Count(args), named = Count(kwargs), consumed = 0;
        if (count + named > schema.Inputs.Length + schema.Attributes.Length) throw Unsupported();

        nint Resolve(int position, string name, bool keywordOnly = false)
        {
            if (position < count)
            {
                if (keywordOnly) throw Unsupported();
                return f.Item(args, position);
            }
            nint value = PyDict_GetItemString(kwargs, name);
            if (value != 0) consumed++;
            return value;
        }

        var inputs = new TensorMetadata[schema.Inputs.Length];
        var indices = new List<ReadOnlyMemory<byte>>(2);
        nint dependency = 0;
        for (int i = 0; i < inputs.Length; ++i)
        {
            var port = schema.Inputs[i];
            nint value = Resolve(port.Position, port.Name);
            if (!layouts.TryGetValue(value, out var metadata)) throw Unsupported();
            inputs[i] = metadata;
            if (port.Name == "dep_token" && TensorAssertions.ReturnsDependency(guard)) dependency = value;
            if (TensorAssertions.NeedsData(guard, port.Name)) indices.Add((predicates ?? throw Unsupported()).Bytes(value));
        }
        var settings = new List<AtenArgument>(schema.Attributes.Length);
        foreach (var attribute in schema.Attributes)
        {
            nint value = Resolve(attribute.Position ?? throw Unsupported(), attribute.Name, attribute.KeywordOnly);
            if (value == 0) continue;
            if (attribute.Name == "assert_msg")
            {
                // A user message must never enter a receipt, cache key or remote program.
                if (f.Type(value) != _str) throw Unsupported();
                settings.Add(new AtenText(attribute.Name, ""));
            }
            else if (guard == TensorProperty.AssertMetadata && value != _none && attribute.Name == "device")
            {
                if (!(f.Type(value) == _deviceType && Name(f.Attr(value, "type")) == "cpu" &&
                    f.Attr(value, "index") == _none || f.Type(value) == _str && Name(value) == "cpu"))
                    throw Unsupported();
                settings.Add(new AtenText(attribute.Name, "cpu"));
            }
            else if (guard == TensorProperty.AssertMetadata && value == _strided && attribute.Name == "layout")
                settings.Add(new AtenText(attribute.Name, "strided"));
            else if (guard is TensorProperty.RangeWithDependency or TensorProperty.SizeWithDependency &&
                f.Type(value) == _integer)
                settings.Add(new AtenInteger(attribute.Name, Int64(value)));
            else if (attribute.Name == "layout" && guard != TensorProperty.AssertMetadata)
            {
                if (!_sparseLayouts.TryGetValue(value, out string? layout)) throw Unsupported();
                settings.Add(new AtenText(attribute.Name, layout));
            }
            else settings.Add(ReadAttribute(f, attribute, value) ?? throw Unsupported());
        }
        if (consumed != named) throw Unsupported();
        AtenOperations.ValidateTensors(schema, new(settings.ToArray()), inputs, indices.ToArray(), token);
        return dependency;
    }
}
