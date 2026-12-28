using System.Text;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed partial class AtenDispatcher
{
    private FxStep ReadTensorDot(Frame f, nint args, nint kwargs, Dictionary<nint, int> slots)
    {
        if (Count(args) > 3) throw Unsupported();
        Span<nint> parameters = stackalloc nint[4];
        Arguments(f, args, kwargs, ["a", "b", "dims", "out"], parameters);
        if (!slots.TryGetValue(parameters[0], out int a) || !slots.TryGetValue(parameters[1], out int b))
            throw Unsupported();
        nint dims = parameters[2];
        long[] left, right;
        if (dims == 0 || f.Type(dims) == _integer)
        {
            int count = dims == 0 ? 2 : Int32(dims);
            if ((uint)count > 32) throw Unsupported();
            left = [.. Enumerable.Range(-count, count).Select(i => (long)i)];
            right = [.. Enumerable.Range(0, count).Select(i => (long)i)];
        }
        else
        {
            if (!Sequence(f, dims) || Count(dims) != 2) throw Unsupported();
            left = Axes(f.Item(dims, 0));
            right = Axes(f.Item(dims, 1));
            if (left.Length != right.Length) throw Unsupported();
        }
        bool output = parameters[3] != 0 && parameters[3] != _none;
        int[] operands = output ? [a, b, slots.TryGetValue(parameters[3], out int dest)
            ? dest : throw Unsupported()] : [a, b];
        return new(FxOp.Aten, a, Call: new("tensordot", output ? "out" : "", operands,
            new(new AtenIntegers("dims_self", left), new AtenIntegers("dims_other", right))));

        long[] Axes(nint values)
        {
            if (!Sequence(f, values)) throw Unsupported();
            return [.. f.Items(values, 32).Select(value => f.Type(value) == _integer ? (long)Int32(value) : throw Unsupported())];
        }
    }

    private FxStep ReadMatrixChain(Frame f, nint args, nint kwargs, Dictionary<nint, int> slots)
    {
        int count = Count(args);
        if (count is < 2 or > 64 || Count(kwargs) != 0) throw Unsupported();
        int[] ids = new int[count];
        for (int i = 0; i < count; ++i)
            if (!slots.TryGetValue(f.Item(args, i), out ids[i])) throw Unsupported();
        return new(FxOp.Aten, ids[0], Call: new("chain_matmul", "", ids, new()));
    }

    // torch.einsum takes variadic tensors or alternating tensor/subscript pairs.
    // Both forms share equation lowering, but preserve their ATen overload.
    private FxStep ReadContraction(Frame f, nint args, nint kwargs, Dictionary<nint, int> slots)
    {
        int count = Count(args);
        if (count is < 2 or > 129 || Count(kwargs) != 0) throw Unsupported();
        var operands = new List<int>();
        nint first = f.Item(args, 0);
        string equation;
        bool sublist = f.Type(first) != _str;
        if (!sublist)
        {
            equation = Name(first);
            if (count == 2 && Sequence(f, f.Item(args, 1)))
                foreach (var item in f.Items(f.Item(args, 1), 64)) Add(item);
            else for (int i = 1; i < count; ++i) Add(f.Item(args, i));
        }
        else
        {
            var text = new StringBuilder();
            for (int i = 0; i + 1 < count; i += 2)
            {
                if (i != 0) text.Append(',');
                Add(f.Item(args, i));
                AppendTerm(text, f.Item(args, i + 1));
            }
            if (count % 2 == 1) AppendTerm(text.Append("->"), f.Item(args, count - 1));
            equation = text.ToString();
        }
        if (operands.Count is < 2 or > 64 || equation.Length > 256 ||
            new EinsteinEquation(equation).Arity != operands.Count) throw Unsupported();
        return new(FxOp.Aten, operands[0], Call: new("einsum", sublist ? "sublist" : "",
            [.. operands], new(new AtenText("equation", equation))));

        void Add(nint value)
        {
            if (!slots.TryGetValue(value, out int index) || operands.Count == 64) throw Unsupported();
            operands.Add(index);
        }

        void AppendTerm(StringBuilder text, nint subscript)
        {
            const string symbols = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
            if (!Sequence(f, subscript)) throw Unsupported();
            foreach (var value in f.Items(subscript, 33))
            {
                if (value == _ellipsis) text.Append("...");
                else
                {
                    if (f.Type(value) != _integer) throw Unsupported();
                    int label = Int32(value);
                    if ((uint)label >= symbols.Length) throw Unsupported();
                    text.Append(symbols[label]);
                }
            }
        }
    }
}
