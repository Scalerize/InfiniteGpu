using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;
using C = InfiniteGPU.Compute.Operators.CollectionFunction;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class ScalarDispatcher
{
    private readonly nint _map, _immutableMap;

    private nint InvokeCollection(Frame frame, LibrarySchema schema, nint args, nint kwargs, HashSet<nint>? owned,
        TensorIdentities? identities)
    {
        int positionals = Frame.Count(args);
        int named = Frame.Count(kwargs);
        int count = schema.Inputs.Length + schema.Attributes.Length;
        if (positionals > count || named > count - positionals) throw Invalid();
        bool compare = AtenOperations.IsTensorComparison(schema);
        if (compare || AtenOperations.IsTensorMap(schema)) identities ??= new TensorIdentities(frame, _torch);
        else identities = null;
        var values = new CollectionValue[count];
        nint receiver = 0;
        for (int i = 0; i < values.Length; ++i)
        {
            var port = i < schema.Inputs.Length ? schema.Inputs[i] : null;
            var attr = port == null ? schema.Attributes[i - schema.Inputs.Length] : null;
            string name = port?.Name ?? attr!.Name;
            nint source = i < positionals ? frame.Item(args, i) : PyDict_GetItemString(kwargs, name);
            if (source == 0)
            {
                if (attr == null) throw Invalid();
                values[i] = AtenOperations.CollectionDefault(attr);
                continue;
            }

            if (i == 0)
            {
                receiver = source;
                // This lease belongs to one FX compilation. A caller-owned object, a live
                // placeholder or an object from a different graph cannot acquire it.
                if (schema.WritesState && owned?.Contains(source) != true) throw Invalid();
            }
            if (i >= positionals) named--;
            bool pairs = (port?.Type ?? attr!.Type).StartsWith("List[Tuple[", StringComparison.Ordinal) ||
                i == 0 && AtenOperations.IsPairSort(schema);
            values[i] = ReadCollection(frame, source, pairs, identities, compare);
        }
        if (named != 0) throw Invalid();
        var call = AtenOperations.BindCollection(schema, values);
        var result = CollectionMath.Evaluate(call, values);
        if (schema.WritesState != result.Updated.HasValue) throw Invalid();
        if (result.Updated is { } updated)
        {
            nint replacement = WriteCollection(frame, updated, identities);
            if (updated.Kind is CollectionKind.List or CollectionKind.Entries && frame.Type(receiver) == _list)
            {
                if (PyList_SetSlice(receiver, 0, Frame.Count(receiver), replacement) < 0) throw Frame.Failed();
            }
            else if (updated.Kind == CollectionKind.Map && frame.Type(receiver) == _map)
            {
                PyDict_Clear(receiver);
                if (PyDict_Update(receiver, replacement) < 0) throw Frame.Failed();
            }
            else throw Invalid();
            if (call.Function is C.ListAppend or C.ListSetItem or C.ListConcatInPlace or C.ListRepeatInPlace)
                return receiver;
        }

        nint value = WriteCollection(frame, result.Value, identities);
        if (result.Value.Kind is CollectionKind.Map or CollectionKind.List or CollectionKind.Entries &&
            call.Function is not (C.ListSize or C.ListDifferentSize)) owned?.Add(value);
        return value;
    }

    internal CollectionValue ReadCollection(Frame frame, nint source, bool pairs = false,
        TensorIdentities? identities = null, bool compareValues = false)
    {
        if (source == _none) return default;
        var type = frame.Type(source);
        int remaining = TextValue.MaximumCharacters;
        if (!pairs && !compareValues && type == _tuple)
            return new(CollectionKind.Pair, [Pair(source)]);
        bool map = type == _map || type == _immutableMap;
        if (!map && type != _list && type != _immutableList && (!pairs && !compareValues || type != _tuple))
            return new(Element(source));

        int count = Frame.Count(source);
        if (count > CollectionValue.Limit) throw Invalid();
        frame.ReserveAttributes(map || pairs ? count * 2 : count);
        if (map)
        {
            var entries = ImmutableArray.CreateBuilder<ModelEntry>(count);
            nint cursor = 0;
            while (PyDict_Next(source, ref cursor, out nint key, out nint item) != 0)
                entries.Add(new(Element(key), Element(item)));
            return new(CollectionKind.Map, entries.MoveToImmutable());
        }
        if (pairs)
        {
            var entries = ImmutableArray.CreateBuilder<ModelEntry>(count);
            for (int i = 0; i < count; ++i) entries.Add(Pair(frame.Item(source, i)));
            return new(CollectionKind.Entries, entries.MoveToImmutable());
        }

        var items = ImmutableArray.CreateBuilder<ModelElement>(count);
        for (int i = 0; i < count; ++i) items.Add(Element(frame.Item(source, i)));
        return new(items.MoveToImmutable());

        ModelEntry Pair(nint value)
        {
            if (frame.Type(value) != _tuple || Frame.Count(value) != 2) throw Invalid();
            return new(Element(frame.Item(value, 0)), Element(frame.Item(value, 1)));
        }

        ModelElement Element(nint value)
        {
            if (identities != null && identities.TryGet(value, out var reference, compareValues)) return reference;
            if (frame.Type(value) != _text) return new(Read(frame, value));
            string text = Frame.Text(value, remaining);
            remaining -= text.Length;
            return new(text);
        }
    }

    internal nint WriteCollection(Frame frame, CollectionValue value, TensorIdentities? identities = null)
    {
        if (value.Kind == CollectionKind.List) frame.ReserveAttributes(value.Items.Length);
        if (value.Kind is CollectionKind.Map or CollectionKind.Entries)
            frame.ReserveAttributes(2 * value.Entries.Length);
        switch (value.Kind)
        {
            case CollectionKind.None: return _none;
            case CollectionKind.Scalar: return Element(value.Element);
            case CollectionKind.Pair: return Pair(value.Entries[0]);
            case CollectionKind.Map:
                nint map = frame.Own(PyDict_New());
                foreach (var (key, item) in value.Entries)
                    if (PyDict_SetItem(map, Element(key), Element(item)) < 0) throw Frame.Failed();
                return map;
            case CollectionKind.Entries:
                var pairs = new nint[value.Entries.Length];
                for (int i = 0; i < pairs.Length; ++i) pairs[i] = Pair(value.Entries[i]);
                return frame.Call(_list, frame.Tuple(pairs));
            case CollectionKind.List:
                var items = new nint[value.Items.Length];
                for (int i = 0; i < items.Length; ++i) items[i] = Element(value.Items[i]);
                return frame.Call(_list, frame.Tuple(items));
            default: throw Invalid();
        }

        nint Pair(ModelEntry entry) => frame.Tuple([Element(entry.Key), Element(entry.Value)]);
        nint Element(ModelElement item) => item.TensorOrdinal is int slot
            ? (identities ?? throw Invalid()).Resolve(slot) : item.Text != null ? frame.AttributeString(item.Text) : Write(frame, item.Numeric);
    }
}
