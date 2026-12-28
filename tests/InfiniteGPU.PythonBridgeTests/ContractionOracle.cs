using System.Runtime.InteropServices;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static class ContractionOracle
{
    internal const int Count = 21;

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var dispatcher = new AtenDispatcher(scope, torch, aten, scope.Import("builtins"));
        var graph = scope.Invoke(scope.Attr(torch, "fx"), "Graph");
        var left = scope.Invoke(graph, "placeholder", scope.String("left"));
        var right = scope.Invoke(graph, "placeholder", scope.String("right"));
        var slots = new Dictionary<nint, int> { [left] = 0, [right] = 1 };
        int calls = 0, elements = 0;
        Compare("ij,jk->ik", [2, 3], [3, 5], Form.Aten);
        Compare("ij,jk->ik", [2, 3], [3, 5], Form.List);
        Compare("ij,jk->ik", [2, 3], [3, 5], Form.Subscripts);
        Compare("i,i->", [7], [7]);
        Compare("i,j", [3], [4]);
        Compare("j,i", [3], [4]);
        Compare("ij,ij->ij", [2, 3], [2, 3]);
        Compare("ji,jk->ikj", [2, 3], [2, 4]);
        Compare("bii,bi->b", [2, 3, 3], [2, 3]);
        Compare("...ij,...jk->...ik", [2, 1, 3, 4], [5, 4, 2]);
        Compare("...i,...i->i", [3, 5], [2, 3, 5]);
        Compare("bqk,bkd->bqd", [2, 3, 2], [2, 2, 4], Form.Aten);
        Compare(" ...ij , ...jk -> ...ik ", [2, 3], [3, 4]);
        Compare("tensordot", [2, 3], [2, 3], Form.DefaultAxes);
        Compare("tensordot", [2, 3], [3, 4], Form.IntegerAxes);
        Compare("tensordot", [2, 3, 4], [4, 3, 2], Form.PairedAxes);
        Compare("kron", [2, 3], [3, 2], Form.Torch);
        Compare("cross", [2, 3], [2, 3], Form.Torch);
        Compare("linalg_cross", [2, 3], [2, 3], Form.Algebra);
        Compare("linalg_multi_dot", [2, 3], [3, 4], Form.AlgebraList);
        Compare("chain_matmul", [2, 3], [3, 4], Form.Torch);
        if (calls != Count) throw new InvalidDataException("Incomplete einsum coverage.");
        Console.Error.WriteLine($"PASS {calls} contractions, {elements} exact values against native PyTorch.");

        void Compare(string expression, int[] lhs, int[] rhs, Form form = Form.Variadic)
        {
            using var f = new Frame();
            var codec = new Tensors(f, torch);
            var first = Input(lhs, 1);
            var second = Input(rhs, 2);
            string name = form is Form.Variadic or Form.List or Form.Subscripts or Form.Aten ? "einsum" : expression;
            nint function = form switch
            {
                Form.Aten => f.Attr(f.Attr(aten, name), "default"),
                Form.Algebra or Form.AlgebraList => f.Attr(f.Attr(torch, "linalg"), name[7..]),
                _ => f.Attr(torch, name)
            };
            nint equation = f.String(expression);
            Console.Error.WriteLine($"Checking {form} contraction {expression}.");
            nint native = f.Call(function, Args(codec.Write(first), codec.Write(second)));
            int budget = 1 << 20;
            var expected = codec.Read(f.Invoke(native, "contiguous"), ref budget);
            var step = dispatcher.Read(f, "call_function", function, f.Tuple(Args(left, right)), f.Own(Api.PyDict_New()), slots);
            if (step.Call?.Name != name || step.Call.Overload != (form == Form.Subscripts ? "sublist" : ""))
                throw new InvalidDataException("Wrong contraction.");
            var actual = executor.Execute(new(calls++, 2, [step], [2]), [first, second], default).Single();
            if (expected.Type != actual.Type || !expected.Shape.AsSpan().SequenceEqual(actual.Shape) ||
                expected.Data.Length != actual.Data.Length)
                throw new InvalidDataException("Contraction result shape differs from the native reference.");
            var reference = MemoryMarshal.Cast<byte, float>(expected.Data);
            var result = MemoryMarshal.Cast<byte, float>(actual.Data);
            for (int i = 0; i < reference.Length; i++)
            {
                if (reference[i] != result[i])
                    throw new InvalidDataException($"Mismatch at element {i}, expected {reference[i]:R}, received {result[i]:R}.");
                if (float.IsNegative(reference[i]) != float.IsNegative(result[i]))
                    throw new InvalidDataException($"Signed zero mismatch at element {i}.");
            }
            elements += actual.Data.Length / sizeof(float);

            nint[] Args(nint a, nint b) => form switch
            {
                Form.Aten or Form.List => [equation, f.Tuple([a, b])],
                Form.Subscripts => [a, Axes(0, 1), b, Axes(1, 2), Axes(0, 2)],
                Form.AlgebraList => [f.Tuple([a, b])],
                Form.DefaultAxes or Form.Torch or Form.Algebra => [a, b],
                Form.IntegerAxes => [a, b, f.Integer(1)],
                Form.PairedAxes => [a, b, f.Tuple([Axes(-1, 1), Axes(0, 1)])],
                _ => [equation, a, b]
            };

            nint Axes(int i, int j) => f.Tuple([f.Integer(i), f.Integer(j)]);
        }

        static FxTensor Input(int[] shape, int seed)
        {
            int length = shape.Aggregate(1, (a, b) => a * b);
            float[] data = [.. Enumerable.Range(0, length).Select(i => ((i * seed + 3) % 7 - 3) * .5f)];
            return new(FxElementType.Float32, shape, MemoryMarshal.AsBytes(data.AsSpan()).ToArray());
        }
    }

    private enum Form { Variadic, List, Subscripts, Aten, DefaultAxes, IntegerAxes, PairedAxes, Torch, Algebra, AlgebraList }
}
