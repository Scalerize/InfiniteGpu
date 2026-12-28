using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using InfiniteGPU.TestHost;
using static InfiniteGPU.TestHost.DelegationFixture;
using F = InfiniteGPU.Compute.Operators.TextFunction;

namespace InfiniteGPU.PythonBridgeTests;

internal static class TextOracle
{
    private sealed record Example(TextValue[] Args, TextValue Expected);

    private static Example Sample(TextFunction function) => function switch
    {
        F.ParseReal => new([new("-1.25")], new(-1.25)),
        F.ParseInteger => new([new("-72")], new(-72L)),
        F.Binary => new([new(-17L)], new("-0b10001")),
        F.Octal => new([new(59L)], new("0o73")),
        F.Hexadecimal => new([new(-127L)], new("-0x7f")),
        F.Format => new([new("layer {} {}"), new("x"), new(15L)], new("layer x 15")),
        F.PercentFormat => new([new("level %d%%"), new(75L)], new("level 75%")),
        F.FormatInteger => new([new(-12L)], new("-12")),
        F.Character => new([new(71L)], new("G")),
        F.Code => new([new("A")], new(65L)),
        F.Length => new([new("image")], new(5L)),
        F.CharacterAt => new([new("image"), new(-2L)], new("g")),
        F.Concat => new([new("image"), new("2")], new("image2")),
        F.Less => new([new("cpu"), new("gpu")], new(true)),
        F.LessOrEqual => new([new("gpu"), new("gpu")], new(true)),
        F.Equal => new([new("aaa"), new("baa")], new(false)),
        F.GreaterOrEqual => new([new("abc"), new("abcd")], new(false)),
        F.Greater => new([new("12"), new("10")], new(true)),
        F.NotEqual => new([new("12"), new("12")], new(false)),
        F.IsAlphaNumeric => new([new("Ab9")], new(true)),
        F.IsAlpha => new([new("A8")], new(false)),
        F.IsDecimal => new([new("08")], new(true)),
        F.IsDigit => new([new("8A")], new(false)),
        F.IsIdentifier => new([new("Task4")], new(true)),
        F.IsLower => new([new("78 ab")], new(true)),
        F.IsNumeric => new([new("-6")], new(false)),
        F.IsPrintable => new([new("x\n")], new(false)),
        F.IsSpace => new([new(" \t\n")], new(true)),
        F.IsTitle => new([new("One Two")], new(true)),
        F.IsUpper => new([new("3 GPU")], new(true)),
        F.Lower => new([new("Hello WORLD!")], new("hello world!")),
        F.Upper => new([new("Hello WORLD!")], new("HELLO WORLD!")),
        F.SwapCase => new([new("Hello WORLD!")], new("hELLO world!")),
        F.Title => new([new("aa.Bb 9c")], new("Aa.Bb 9C")),
        F.Capitalize => new([new("gpu ID")], new("Gpu id")),
        F.Center => new([new("ax"), new(5L), new("+")], new("++ax+")),
        F.PadRight => new([new("a"), new(4L), new("b")], new("abbb")),
        F.PadLeft => new([new("a"), new(4L), new("b")], new("bbba")),
        F.ZeroFill => new([new("7"), new(4L)], new("0007")),
        F.Trim => new([new("\ta b \n")], new("a b")),
        F.TrimStart => new([new("-++a b--"), new("+-")], new("a b--")),
        F.TrimEnd => new([new("-++a b--"), new("+-")], new("-++a b")),
        F.ExpandTabs => new([new("x\ty\tz"), new(4L)], new("x   y   z")),
        F.Slice => new([new("abcdef"), new(1L), new(5L), new(2L)], new("bd")),
        F.Count => new([new("ababa"), new("ab")], new(2L)),
        F.StartsWith => new([new("ababa"), new("ba"), new(1L), new(5L)], new(true)),
        F.EndsWith => new([new("ababa"), new("ba")], new(true)),
        F.Find => new([new("xa-xa"), new("a")], new(1L)),
        F.ReverseFind => new([new("xa-xa"), new("a")], new(4L)),
        F.Index => new([new("xa-xa"), new("xa")], new(0L)),
        F.ReverseIndex => new([new("xa-xa"), new("xa")], new(3L)),
        F.Replace => new([new("aba aba"), new("a"), new("A"), new(2L)], new("AbA aba")),
        F.Partition => new([new("aa-bb-cc"), new("-")], new(["aa", "-", "bb-cc"], tuple: true)),
        F.ReversePartition => new([new("aa-bb-cc"), new("-")], new(["aa-bb", "-", "cc"], tuple: true)),
        F.Characters => new([new("abc")], new(["a", "b", "c"])),
        F.Split => new([new("aa-bb-cc"), new("-"), new(1L)], new(["aa", "bb-cc"])),
        F.ReverseSplit => new([new("aa-bb-cc"), new("-"), new(1L)], new(["aa-bb", "cc"])),
        F.SplitLines => new([new("a\nb\nc\n")], new(["a", "b", "c"])),
        F.Join => new([new("/"), new(["a", "b", "c"])], new("a/b/c")),
        F.Contains => new([new(["a", "b", "c"]), new("b")], new(true)),
        F.Any => new([new(["", "z"])], new(true)),
        F.CountItem => new([new(["X", "x", "X"]), new("X")], new(2L)),
        F.SequenceEqual => new([new(["x", "y"]), new(["x", "y"])], new(true)),
        F.SequenceNotEqual => new([new(["x", "y"]), new(["y", "x"])], new(true)),
        F.IndexOf => new([new(["A", "b", "x"]), new("x")], new(2L)),
        F.Sort => new([new(["b", "c", "A"])], new(["A", "b", "c"])),
        _ => throw new InvalidDataException("A text fixture is missing.")
    };

    private static IEnumerable<LibrarySchema> Schemas() => AtenOperations.TextSignatures
        .OrderBy(x => x.Name, StringComparer.Ordinal).ThenBy(x => x.Overload, StringComparer.Ordinal)
        .Select(x => AtenOperations.Resolve(x.Name, x.Overload) ?? throw new InvalidDataException("ATen text schema missing."));

    internal static void Contracts()
    {
        var proof = new SignatureEvidence();
        int count = 0;
        foreach (var schema in Schemas())
        {
            proof.Verify(schema, () =>
            {
                var function = AtenOperations.TextKind(schema) ?? throw new InvalidDataException("Invalid text schema.");
                var sample = Sample(function);
                var inputs = new TextValue[Math.Max(schema.Attributes.Length, sample.Args.Length)];
                sample.Args.CopyTo(inputs, 0);
                for (int i = sample.Args.Length; i < inputs.Length; ++i)
                    inputs[i] = AtenOperations.TextDefault(schema.Attributes[i]);
                var actual = TextMath.Evaluate(AtenOperations.BindText(schema, inputs), inputs);
                Check(schema, sample.Expected, actual);
                proof.Text(schema, inputs, actual);
            });
            count++;
        }
        if (count != Enum.GetValues<TextFunction>().Length) throw new InvalidDataException("Text coverage mismatch.");
        proof.Complete(nameof(TextOracle));
        Console.WriteLine($"PASS {proof.CasesRun} bounded model text expressions.");
    }

    private static void Check(LibrarySchema schema, TextValue expected, TextValue actual)
    {
        if (expected.Kind == actual.Kind && (expected.Kind switch
        {
            TextValueKind.String => expected.Text == actual.Text,
            TextValueKind.Integer => expected.Integer == actual.Integer,
            TextValueKind.Boolean => expected.Boolean == actual.Boolean,
            TextValueKind.Real => expected.Real == actual.Real,
            TextValueKind.List or TextValueKind.Tuple => expected.Items.AsSpan().SequenceEqual(actual.Items.AsSpan()),
            _ => false
        })) return;
        throw new InvalidDataException($"ATen text mismatch for {schema.Name}.{schema.Overload} ({expected.Kind}, {actual.Kind}).");
    }

    internal static void Run(string runtime, string model)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var compiler = new FxCompiler(scope, torch);
        var dispatcher = compiler.Scalars;
        var failures = new List<string>();
        int count = 0;
        foreach (var schema in Schemas())
        {
            string stage = "target";
            try
            {
                using var f = new Frame();
                nint function = schema.Name == "str" ? f.Attr(f.Import("builtins"), "str") :
                    f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
                var sample = Sample(AtenOperations.TextKind(schema)!.Value);
                nint[] args = sample.Args.Select(x => dispatcher.WriteText(f, x)).ToArray();
                stage = "reference";
                var expected = dispatcher.ReadText(f, schema.Name is "str" or "format" or "percentFormat"
                    ? AttributeReference.Run(f, torch, schema, args, dispatcher.WriteText(f, sample.Expected)).Value
                    : f.Call(function, args));
                stage = "dispatch";
                if (!dispatcher.TryCall(f, function, f.Tuple(args), f.Own(Api.PyDict_New()), out var actual))
                    throw new InvalidDataException("Missing native text binding.");
                Check(schema, expected, dispatcher.ReadText(f, actual));
                count++;
            }
            catch (Exception error) when (SignatureEvidence.MayContinue(error))
            {
                failures.Add($"{schema.Name}.{schema.Overload} {stage} ({error.GetType().Name})");
            }
        }
        int collections = CollectionOracle.Compare(torch, aten, dispatcher, failures);
        int queries = QueryOracle.Compare(torch, aten, dispatcher, failures);
        NamedAxisOracle.Compare(torch, aten, compiler, failures);
        DiagnosticOracle.Compare(torch, aten, failures);
        WeightQuantizationOracle.Compare(torch, aten, failures);
        FusedDropoutOracle.Compare(torch, aten, failures);
        DenseAttentionOracle.Compare(torch, aten, compiler, failures);
        ControlOracle.Compare(torch, aten, failures);
        TensorFileOracle.Compare(torch, aten, failures);
        DeviceResourceOracle.Compare(torch, aten, failures);
        ForwardDualOracle.Compare(torch, aten, compiler, failures);
        OutputResizeOracle.Compare(torch, aten, compiler, failures);
        AutogradOracle.Compare(torch, failures);
        SenderOutputOracle.Compare(torch, aten, compiler);
        XorReductionOracle.Compare(torch, aten, failures);
        if (failures.Count != 0) throw new InvalidDataException($"Failed attribute comparisons: {string.Join(", ", failures)}.");

        var graph = scope.Invoke(scope.Attr(torch, "fx"), "Graph");
        var x = scope.Invoke(graph, "placeholder", scope.String("x"));
        var split = Node("split", "str", scope.String("a-b-c"), scope.String("-"));
        var join = Node("join", "default", scope.String(""), split);
        var length = Node("len", "str", join);
        var values = scope.Call(scope.Attr(scope.Import("builtins"), "list"), scope.Tuple([scope.Integer(1), scope.Integer(2)]));
        var own = Node("copy", "t", values);
        Node("append", "t", own, length);
        var size = Node("len", "t", own);
        var total = Node("add", "int", size, length);
        var product = scope.Invoke(graph, "call_function", scope.Attr(torch, "mul"), scope.Tuple([x, total]));
        scope.Invoke(graph, "output", product);
        var module = scope.Invoke(scope.Import("types"), "SimpleNamespace");
        Frame.Set(module, "graph", graph);
        var plan = compiler.Read(scope, 0, module);
        if (plan.Region.Steps.Count != 1) throw new InvalidDataException("Text escaped the model attribute expression.");
        float[] numbers = [1, 0, -2.25f, 4];
        var input = new FxTensor(FxElementType.Float32, [4], MemoryMarshal.AsBytes(numbers.AsSpan()).ToArray());
        var result = executor.Execute(plan.Region, [input], default).Single();
        if (!MemoryMarshal.Cast<byte, float>(result.Data).SequenceEqual(new float[] { 6, 0, -13.5f, 24 }))
            throw new InvalidDataException("Incorrect tensor result for a text-derived scalar.");
        Console.Error.WriteLine($"PASS {count} text, {queries} graph query and {collections} collection overloads against PyTorch and one tensor-only FX call.");

        nint Node(string name, string overload, params nint[] args) =>
            scope.Invoke(graph, "call_function", scope.Attr(scope.Attr(aten, name), overload), scope.Tuple(args));
    }
}
