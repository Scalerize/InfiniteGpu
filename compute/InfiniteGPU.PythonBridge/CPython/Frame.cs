using System.Runtime.InteropServices;
using static InfiniteGPU.PythonBridge.CPython.Api;

namespace InfiniteGPU.PythonBridge.CPython;

/// <summary>One scope per native callback. Keep every new reference alive only until its last frame unwinds under the GIL.</summary>
internal sealed class Frame : IDisposable
{
    private readonly List<nint> _owned = [];
    // Attribute intermediates stay referenced until the frame is released. Bound their
    // cumulative cost even when a graph repeatedly expands the same list or string.
    private int _remainingElements = 128 * 1024;
    private int _remainingCharacters = 4 * 1024 * 1024;

    internal void ReserveAttributes(int elements)
    {
        if ((uint)elements > (uint)_remainingElements) throw new NotSupportedException("Too many model values.");
        _remainingElements -= elements;
    }

    internal nint AttributeString(string text)
    {
        if (text.Length > _remainingCharacters) throw new NotSupportedException("Too much model text.");
        _remainingCharacters -= text.Length;
        return String(text);
    }

    internal nint Own(nint value)
    {
        if (value == 0) throw Failed();
        _owned.Add(value);
        return value;
    }

    internal static nint Retain(nint value)
    {
        Py_IncRef(value);
        return value;
    }

    internal nint Import(string name) => Own(PyImport_ImportModule(name));
    internal nint Attr(nint target, string name) => Own(PyObject_GetAttrString(target, name));
    internal static void Set(nint target, string name, nint value)
    {
        if (PyObject_SetAttrString(target, name, value) != 0) throw Failed();
    }
    internal nint Item(nint target, int index) => Own(PySequence_GetItem(target, index));
    internal nint Type(nint target) => Own(PyObject_Type(target));
    internal nint String(string value) => Own(PyUnicode_FromString(value));
    internal nint Integer(int value) => Own(PyLong_FromLong(value));
    internal nint Boolean(bool value) => Own(PyBool_FromLong(value ? 1 : 0));
    internal unsafe nint Bytes(ReadOnlySpan<byte> buffer)
    {
        fixed (byte* bytes = buffer)
            return Own(PyByteArray_FromStringAndSize(bytes, buffer.Length));
    }
    internal nint Call(nint function, params ReadOnlySpan<nint> args) => Own(PyObject_Call(function, Tuple(args), 0));
    internal nint Invoke(nint target, string name, params ReadOnlySpan<nint> args) => Call(Attr(target, name), args);

    internal nint CallNamed(nint function, nint argument, params ReadOnlySpan<(string Name, nint Value)> keywords)
    {
        var dict = Own(PyDict_New());
        foreach (var (name, value) in keywords)
            if (PyDict_SetItemString(dict, name, value) != 0) throw Failed();
        return Own(PyObject_Call(function, Tuple([argument]), dict));
    }

    internal nint Tuple(ReadOnlySpan<nint> items)
    {
        var tuple = Own(PyTuple_New(items.Length));
        for (int i = 0; i < items.Length; i++)
            if (PyTuple_SetItem(tuple, i, Retain(items[i])) != 0) throw Failed();
        return tuple;
    }

    internal IEnumerable<nint> Items(nint sequence, int limit)
    {
        var iter = Own(PyObject_GetIter(sequence));
        while (PyIter_Next(iter) is var item && item != 0)
        {
            Own(item);
            if (--limit < 0) throw new InvalidDataException("FX sequence exceeds its limit.");
            yield return item;
        }
        Check();
    }

    internal static int Count(nint sequence)
    {
        nint count = PyObject_Size(sequence);
        if (count < 0) throw Failed();
        return checked((int)count);
    }

    internal static int Int32(nint number) => checked((int)Int64(number));

    internal static long Int64(nint number)
    {
        var result = PyLong_AsLongLong(number);
        Check();
        return result;
    }

    internal static string Name(nint value) => Text(value, 256);

    internal static string Text(nint value, int maximumBytes)
    {
        var data = PyUnicode_AsUTF8AndSize(value, out var length);
        if (data == 0 || length < 0 || length > maximumBytes) throw Failed();
        return Marshal.PtrToStringUTF8(data, (int)length);
    }

    private static void Check()
    {
        if (PyErr_Occurred() != 0) throw Failed();
    }

    internal static InvalidOperationException Failed()
    {
        // Never propagate an exception message from the model across the worker boundary.
        PyErr_Clear();
        return new InvalidOperationException("The Python runtime rejected a bridge operation.");
    }

    public void Dispose()
    {
        for (int i = _owned.Count - 1; i >= 0; --i) Py_DecRef(_owned[i]);
        _owned.Clear();
    }
}
