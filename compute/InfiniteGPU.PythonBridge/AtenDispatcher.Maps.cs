using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class AtenDispatcher
{
    internal AtenTensorMap? ReadMap(Frame f, nint target, nint args, nint kwargs,
        Dictionary<nint, int> slots, Dictionary<nint, int[]> lists)
    {
        if (!_functions.TryGetValue(target, out var signatures) ||
            !signatures[0].Name.StartsWith("_foreach_", StringComparison.Ordinal)) return null;
        int count = Count(args);
        int named = Count(kwargs);
        foreach (var signature in signatures)
        {
            var schema = AtenOperations.Resolve(signature.Name, signature.Overload);
            if (schema == null || !AtenOperations.IsMap(schema) ||
                count + named > schema.Inputs.Length + schema.Attributes.Length) continue;

            int seen = 0;
            var operands = new List<int[]>();
            foreach (var port in schema.Inputs)
            {
                if (port.Out && port.Position < count) break;
                var input = Value(port.Position, port.Name);
                if (input == 0) break;
                if (!port.List)
                {
                    if (!(AtenOperations.HasSharedScalar(schema) || AtenOperations.HasScaleVector(schema)) ||
                        !slots.TryGetValue(input, out int shared)) break;
                    operands.Add([shared]);
                }
                else if (lists.TryGetValue(input, out var group)) operands.Add(group);
                else if (Sequence(f, input))
                {
                    var entries = f.Items(input, AtenOperations.MaximumMapLength).ToArray();
                    if (!entries.All(slots.ContainsKey)) break;
                    operands.Add(Array.ConvertAll(entries, n => slots[n]));
                }
                else break;
            }
            if (operands.Count != schema.Inputs.Length) continue;

            var attributes = new List<AtenArgument>();
            List<AtenArgument>? scalars = null;
            if (!ReadValues() || seen != named) continue;
            return AtenOperations.ExpandMap(schema, operands, new(attributes.ToArray()), scalars);

            nint Value(int position, string name)
            {
                if (position < count) return f.Item(args, position);
                var result = PyDict_GetItemString(kwargs, name);
                if (result != 0) seen++;
                return result;
            }

            bool ReadValues()
            {
                foreach (var attr in schema.Attributes)
                {
                    if (attr.Position is not int position || attr.KeywordOnly && position < count) return false;
                    var value = Value(position, attr.Name);
                    if (value == 0)
                    {
                        if (attr.Required) return false;
                        continue;
                    }
                    if (attr.Type == "List[number]")
                    {
                        if (scalars != null || !Sequence(f, value)) return false;
                        scalars = [];
                        foreach (var item in f.Items(value, AtenOperations.MaximumMapLength))
                        {
                            var type = f.Type(item);
                            if (type == _integer) scalars.Add(new AtenInteger(attr.Name, Int32(item)));
                            else if (type == _float) scalars.Add(new AtenNumber(attr.Name, PyFloat_AsDouble(item)));
                            else return false;
                        }
                    }
                    else if (ReadAttribute(f, attr, value) is { } parsed) attributes.Add(parsed);
                    else return false;
                }
                return true;
            }
        }
        throw Unsupported();
    }
}
