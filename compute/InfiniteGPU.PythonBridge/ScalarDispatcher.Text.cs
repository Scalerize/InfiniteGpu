using System.Collections.Immutable;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class ScalarDispatcher
{
    private readonly nint _text, _list, _immutableList, _tuple, _none;

    private nint InvokeText(Frame frame, LibrarySchema schema, nint args, nint kwargs)
    {
        int positionals = Frame.Count(args);
        int named = Frame.Count(kwargs);
        if (schema.Name is "format" or "percentFormat")
        {
            if (named != 0 || positionals is 0 or > 128) throw Invalid();
            var variadic = new TextValue[positionals];
            for (int i = 0; i < variadic.Length; ++i) variadic[i] = ReadText(frame, frame.Item(args, i));
            var formatting = AtenOperations.BindText(schema, variadic);
            return WriteText(frame, TextMath.Evaluate(formatting, variadic));
        }
        if (positionals > schema.Attributes.Length || named > schema.Attributes.Length - positionals) throw Invalid();
        var values = new TextValue[schema.Attributes.Length];
        for (int i = 0; i < values.Length; ++i)
        {
            var parameter = schema.Attributes[i];
            nint source = i < positionals ? frame.Item(args, i) : PyDict_GetItemString(kwargs, parameter.Name);
            if (source == 0)
                values[i] = AtenOperations.TextDefault(parameter);
            else
            {
                if (i >= positionals) named--;
                values[i] = ReadText(frame, source);
            }
        }
        if (named != 0) throw Invalid();
        var function = AtenOperations.BindText(schema, values);
        return WriteText(frame, TextMath.Evaluate(function, values));
    }

    internal TextValue ReadText(Frame frame, nint source)
    {
        if (source == _none) return default;
        var type = frame.Type(source);
        if (type == _text) return new(Frame.Text(source, TextValue.MaximumCharacters));
        if (type == _integer) return new(Frame.Int64(source));
        if (type == _boolean) return new(Frame.Int64(source) != 0);
        if (type == _real) return new(PyFloat_AsDouble(source));
        if (type != _list && type != _immutableList && type != _tuple) throw Invalid();

        int count = Frame.Count(source);
        if (count > TextValue.MaximumItems || type == _tuple && count != 3) throw Invalid();
        frame.ReserveAttributes(count);
        int remaining = TextValue.MaximumCharacters;
        var items = ImmutableArray.CreateBuilder<string>(count);
        for (int i = 0; i < count; ++i)
        {
            var item = frame.Item(source, i);
            if (frame.Type(item) != _text) throw Invalid();
            string value = Frame.Text(item, remaining);
            remaining -= value.Length;
            items.Add(value);
        }
        return new(items.MoveToImmutable(), tuple: type == _tuple);
    }

    internal nint WriteText(Frame frame, TextValue value)
    {
        return value.Kind switch
        {
            TextValueKind.None => _none,
            TextValueKind.Integer => frame.Own(PyLong_FromLongLong(value.Integer)),
            TextValueKind.Boolean => frame.Boolean(value.Boolean),
            TextValueKind.Real => frame.Own(PyFloat_FromDouble(value.Real)),
            TextValueKind.String => frame.AttributeString(value.Text),
            TextValueKind.Tuple => Parts(),
            TextValueKind.List => frame.Call(_list, Parts()),
            _ => throw Invalid()
        };

        nint Parts()
        {
            frame.ReserveAttributes(value.Items.Length);
            var items = new nint[value.Items.Length];
            for (int i = 0; i < items.Length; ++i) items[i] = frame.AttributeString(value.Items[i]);
            return frame.Tuple(items);
        }
    }
}
