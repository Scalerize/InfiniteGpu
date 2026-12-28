using System;
using System.Linq;

namespace InfiniteGPU.Formats.Onnx.Graph;

internal sealed partial class CategoricalGraph
{
    private void Count(string input, string output, int width)
    {
        var same = _builder.Call("Equal", [input, input]);
        var number = _builder.Long(width);
        _builder.Assign(output, "Where", [same, number, number]);
    }

    private void Select(Table source, string output, Func<string, long> lookup, bool boolean = false)
    {
        // The helper axis only exists for the parts of StringSplit. The original codes
        // stay intact even for keys outside the exact range of a floating-point integer.
        string input = source.Input;
        if (source.Parts)
        {
            string axis = _names.Fresh("categoryAxis");
            _axes.Add(new global::Onnx.TensorProto
            {
                Name = axis, DataType = 7, Dims = { 1 }, Int64Data = { source.Dimensions.Length }
            });
            input = _builder.Call("Unsqueeze", [input, axis]);
        }
        string Values(string[] labels) => source.Parts
            ? _builder.Vector(labels.Select(lookup).ToArray()) : _builder.Long(lookup(labels[0]));
        string result = Values(source.Unknown);
        for (int i = 0; i < source.Keys.Length; ++i)
        {
            _token.ThrowIfCancellationRequested();
            string selected = _builder.Call("Equal", [input, _builder.Long(source.Keys[i])]);
            string next = !boolean && i == source.Keys.Length - 1 ? output : _names.Fresh("category");
            _builder.Assign(next, "Where", [selected, Values(source.Rows[i]), result]);
            result = next;
        }
        if (boolean) _builder.Assign(output, "Equal", [result, _builder.Long(1)]);
    }
}
