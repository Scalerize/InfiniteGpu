using System.Globalization;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class SparseMatrixOracle
{
    internal const int NestedReferenceCount = 13;
    internal const int ComponentCount = 24;

    internal static void Run(string runtime, string model, bool nestedReferencesOnly = false, bool componentsOnly = false,
        bool jaggedDestinationOnly = false, bool paddedOnly = false)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var real = scope.Attr(scope.Import("builtins"), "float");
        var compiler = new FxCompiler(scope, torch);
        var cases = AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(Includes).Where(s => paddedOnly ? s.Name == "to_padded_tensor" :
                jaggedDestinationOnly ? s is { Name: "_nested_view_from_jagged_copy", WritesState: true } :
                componentsOnly ? AtenOperations.IsStoredComponent(s) :
                !nestedReferencesOnly || AtenOperations.IsJagged(s) ||
                s.WritesState && AtenOperations.IsBatchMetadata(s))
            .OrderBy(s => s.Signature, StringComparer.Ordinal).ToArray();
        int count = paddedOnly ? 2 : jaggedDestinationOnly ? 1 : componentsOnly ? ComponentCount : nestedReferencesOnly ? NestedReferenceCount : Count;
        int writes = paddedOnly || jaggedDestinationOnly ? 1 : componentsOnly ? 8 : nestedReferencesOnly ? 5 : Destinations + Mutations;
        if (cases.Length != count || cases.Count(s => s.WritesState) != writes ||
            cases.DistinctBy(s => (s.Name, s.Overload)).Count() != count)
            throw new InvalidDataException("A sparse signature is missing.");
        int calls = 0;
        var equivalent = new HashSet<string>(StringComparer.Ordinal);
        var failures = new List<string>();
        foreach (var schema in cases)
        {
            string label = schema.Name + (schema.Overload == "" ? "" : "." + schema.Overload);
            Console.Error.WriteLine($"Checking {label}.");
            try
            {
                Check(schema, label);
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or NotSupportedException)
            {
                string problem = $"{label} ({ex.GetType().Name})";
                failures.Add(problem);
                Console.Error.WriteLine($"FAIL {problem}");
            }
        }
        if (failures.Count != 0 || calls != count)
            throw new InvalidDataException($"Executed {calls}/{count} sparse calls. " + string.Join(", ", failures));
        Console.Error.WriteLine($"PASS {calls} exact sparse signatures through C# vs independent fixtures and PyTorch " +
            $"({calls - equivalent.Count} direct, {equivalent.Count} explicitly composed references).");

        void Check(LibrarySchema schema, string label)
        {
            var sample = Create(schema);
            using var f = new Frame();
            if (AtenOperations.IsJagged(schema)) f.Import("torch.nested._internal.ops");
            var codec = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var symbolic = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToList();
            var result = Project(symbolic, true);
            f.Invoke(graph, "output", f.Tuple([result]));
            var plan = compiler.Read(f, calls, module);
            var binding = FxBinding.ForExecution(plan.Region, sample.Inputs, 1 << 20, false, default);
            CheckContracts(binding, schema);
            var outputs = executor.Execute(plan.Region, sample.Inputs, default);
            ++calls;
            if (outputs.Count != 1 || !Matches(schema, outputs[0], sample.Expected))
                throw new InvalidDataException($"Incorrect sparse broker output for {label}.");
            var native = sample.Inputs.Select(codec.Write).ToList();
            var expected = Project(native, false);
            int budget = 1 << 20;
            if (!Matches(schema, codec.Read(f.Invoke(expected, "contiguous"), ref budget), sample.Expected))
                failures.Add($"{label} output");
            for (int i = 0; i < sample.Inputs.Length; ++i)
                if (!Equal(sample.Inputs[i], codec.Read(native[i], ref budget))) failures.Add($"{label} input {i}");
            if (schema.WritesState)
            {
                var target = AtenOperations.IsSparseMutation(schema)
                    ? f.Invoke(native[sample.Inputs.Length], "to_dense")
                    : AtenOperations.OwnsSparseResult(schema)
                    ? f.Invoke(native[^3], "to_dense")
                    : schema.Name == "_nested_view_from_jagged_copy"
                    ? f.Invoke(native[^3], "values")
                    : AtenOperations.OwnsBatchResult(schema)
                    ? f.Invoke(native[^3], "to_padded_tensor", f.Integer(-2), f.Tuple([f.Integer(2), f.Integer(3), f.Integer(2)]))
                    : native[sample.Inputs.Length];
                if (!Matches(schema, codec.Read(f.Invoke(target, "contiguous"), ref budget), sample.Expected))
                    failures.Add($"{label} destination");
            }

            nint Project(List<nint> slots, bool expression)
            {
                foreach (var step in sample.Program.Steps)
                {
                    var call = step.Call ?? throw new InvalidDataException();
                    var op = f.Attr(f.Attr(aten, call.Name), call.Overload.Length == 0 ? "default" : call.Overload);
                    var descriptor = call.Resolve();
                    var named = f.Own(Api.PyDict_New());
                    bool list = descriptor.Inputs is [{ List: true }, ..];
                    int positionals = list ? call.Slots.Length - (descriptor.WritesState ? 1 : 0) :
                        descriptor.Inputs is [{ Position: 0 }, ..] ? 1 : 0;
                    var args = list ? f.Tuple([f.Tuple([.. call.Slots.Take(positionals).Select(i => slots[i])])]) :
                        positionals == 1 ? f.Tuple([slots[call.Slots[0]]]) : f.Tuple([]);
                    for (int i = positionals; i < call.Slots.Length; ++i)
                        Set(list || descriptor.WritesState && i == call.Slots.Length - 1 &&
                            descriptor.Name == "_nested_view_from_jagged_copy" ? "out" : descriptor.Inputs[i].Name, slots[call.Slots[i]]);
                    if (descriptor.Name == "_embedding_bag_sparse_backward" && call.Slots.Length == 5)
                        Set("per_sample_weights", f.Attr(f.Import("builtins"), "None"));
                    foreach (var argument in call.Arguments.Values)
                        Set(argument.Name, argument switch
                        {
                            AtenInteger value => f.Integer(checked((int)value.Value)),
                            AtenIntegers values => f.Tuple([.. values.Values.Select(value => f.Integer(checked((int)value)))]),
                            AtenNumber value => f.Call(real, f.String(value.Value.ToString("R", CultureInfo.InvariantCulture))),
                            AtenType { Value: ScalarType.Float32 } => f.Attr(torch, "float32"),
                            AtenType { Value: ScalarType.Int64 } => f.Attr(torch, "int64"),
                            AtenFlag value => f.Boolean(value.Value),
                            AtenNone => f.Attr(f.Import("builtins"), "None"),
                            AtenText { Name: "layout" } value => f.Attr(torch, value.Value),
                            AtenText value => f.String(value.Value),
                            _ => throw new InvalidDataException("Unexpected sparse option.")
                        });
                    if (!expression && descriptor.WritesState &&
                        (AtenOperations.IsBatchMetadata(descriptor) || AtenOperations.IsStoredComponent(descriptor)))
                        f.Invoke(slots[call.Slots[^1]], "fill_", f.Integer(-1));
                    if (!expression && descriptor.WritesState && AtenOperations.OwnsBatchResult(descriptor))
                        f.Invoke(f.Invoke(slots[call.Slots[^1]], "values"), "fill_", f.Integer(37));
                    if (!expression && AtenOperations.IsCooDestination(descriptor))
                    {
                        var nonzero = f.Invoke(torch, "ones", f.Tuple([f.Integer(2), f.Integer(3)]));
                        f.Invoke(slots[call.Slots[^1]], "copy_", f.Invoke(nonzero, "to_sparse"));
                    }
                    else if (!expression && descriptor.WritesState && AtenOperations.OwnsSparseResult(descriptor) &&
                        !AtenOperations.IsSparseMutation(descriptor))
                    {
                        // The allocation is shape-equivalent to the requested result.
                        // Poison its payload to prove the native call really overwrites it.
                        var sparse = slots[call.Slots[^1]];
                        var payload = f.Invoke(sparse, descriptor.Name is "_to_sparse_csr" or "_to_sparse_csc" or
                            "_to_sparse_bsr" or "_to_sparse_bsc" or "sparse_sampled_addmm" or
                            "_sparse_csr_sum" or "_sparse_csr_prod" ? "values" : "_values");
                        f.Invoke(payload, "fill_", f.Integer(37));
                    }
                    if (expression) slots.Add(f.Invoke(graph, "call_function", op, args, named));
                    else if (call.Name == "_spsolve")
                    {
                        // The CPU bundle need not contain a vendor sparse solver.
                        // Always report the actual reference route separately.
                        var dense = f.Invoke(slots[call.Slots[0]], "to_dense");
                        slots.Add(f.Invoke(f.Attr(torch, "linalg"), "solve", dense, slots[call.Slots[1]]));
                        if (equivalent.Add(label))
                            Console.Error.WriteLine("Equivalent reference for _spsolve via dense torch.linalg.solve and residual.");
                    }
                    else
                    {
                        var nativeResult = Api.PyObject_Call(op, args, named);
                        if (nativeResult == 0)
                        {
                            // Never log arbitrary exception text or a trace from the interpreter.
                            var exception = f.Own(Api.PyErr_GetRaisedException());
                            var content = f.Call(f.Attr(f.Import("builtins"), "str"), exception);
                            var ptr = Api.PyUnicode_AsUTF8AndSize(content, out var length);
                            if (ptr == 0) throw Frame.Failed();
                            var message = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(ptr, (int)Math.Min((long)length, 512L))!;
                            // The CPU wheel omits the generated copy kernel for sparse COO and
                            // several generated out kernels for nested tensors. Never substitute
                            // for a shape, dtype, argument, numerical or other runtime failure.
                            bool broadcast = call.Name == "_sparse_broadcast_to_copy";
                            bool metadataOut = descriptor.WritesState && AtenOperations.IsBatchProjection(descriptor);
                            bool jaggedCopy = call.Name is "_nested_view_from_jagged_copy" or "_nested_get_values_copy";
                            bool fieldCopy = AtenOperations.IsStoredComponent(descriptor) &&
                                !AtenOperations.IsComponentView(descriptor);
                            bool batchOut = call.Overload == "out" && call.Name is
                                "_nested_from_padded" or "_nested_from_padded_and_nested_example" or
                                "_nested_tensor_from_mask" or "_nested_tensor_from_tensor_list" or
                                "_nested_view_from_buffer_copy";
                            bool missing = f.Attr(exception, "__class__") == f.Attr(f.Import("builtins"), "NotImplementedError") &&
                                (message.Contains("backend", StringComparison.OrdinalIgnoreCase) &&
                                 message.Contains("aten::" + call.Name, StringComparison.Ordinal) ||
                                 jaggedCopy && message == "aten." + call.Name + "." +
                                    (call.Overload == "" ? "default" : call.Overload));
                            if (missing && call.Name == "_nested_get_jagged_dummy")
                            {
                                // PyTorch 2.10 installs the CPU entry in a scoped library. Its
                                // own nested_view_from_values_offsets uses this singleton when
                                // the CPU registration has expired. Verify the same sentinel
                                // through the actual NestedTensor dispatcher.
                                var nestedModule = f.Import("torch.nested._internal.nested_tensor");
                                var sentinel = f.Invoke(nestedModule, "_nt_view_dummy");
                                var resolved = f.Call(op, sentinel);
                                if (resolved != sentinel) throw new InvalidDataException("Unexpected jagged witness.");
                                slots.Add(resolved);
                                if (schema.Name == call.Name && equivalent.Add(label))
                                    Console.Error.WriteLine("Equivalent reference for the jagged dummy via PyTorch NestedTensor dispatch.");
                                continue;
                            }
                            if (missing && (broadcast || batchOut || metadataOut || jaggedCopy || fieldCopy))
                            {
                                nint destination = descriptor.WritesState ? f.Invoke(named, "pop", f.String("out")) : 0;
                                var reference = f.Attr(f.Attr(aten, broadcast || jaggedCopy || fieldCopy ?
                                    call.Name[..^5] : call.Name), "default");
                                var functional = f.Own(Api.PyObject_Call(reference, args, named));
                                if (destination != 0 && call.Name == "_nested_view_from_jagged_copy")
                                {
                                    if (Api.PyObject_IsTrue(f.Invoke(torch, "equal", f.Invoke(destination, "offsets"),
                                        f.Invoke(functional, "offsets"))) != 1)
                                        throw new InvalidDataException("A jagged output changed its offsets.");
                                    f.Invoke(f.Invoke(destination, "values"), "copy_", f.Invoke(functional, "values"));
                                    slots.Add(destination);
                                }
                                else if (!batchOut)
                                {
                                    slots.Add(destination == 0 ? f.Invoke(functional, "clone") :
                                        f.Invoke(destination, "copy_", functional));
                                }
                                else
                                {
                                    var sizes = f.Attr(f.Attr(aten, "_nested_tensor_size"), "default");
                                    if (Api.PyObject_IsTrue(f.Invoke(torch, "equal", f.Call(sizes, destination),
                                        f.Call(sizes, functional))) != 1)
                                        throw new InvalidDataException("A nested output changed its private allocation.");
                                    f.Invoke(f.Invoke(destination, "values"), "copy_", f.Invoke(functional, "values"));
                                    slots.Add(destination);
                                }
                                if (equivalent.Add(label)) Console.Error.WriteLine(
                                    $"Equivalent reference for {label} via PyTorch functional operator and explicit copy.");
                                continue;
                            }
                            string hint = new[] { "memory format", "strides", "contiguous", "unsupported",
                                "not implemented", "no kernel", "layout", "backend", "keyword", "argument", "dtype", "shape", "size" }
                                .FirstOrDefault(k => message.Contains(k, StringComparison.OrdinalIgnoreCase)) ?? "unknown";
                            Console.Error.WriteLine($"Native rejection in {label} at {call.Name} ({hint})");
                            throw new InvalidOperationException();
                        }
                        slots.Add(f.Own(nativeResult));
                    }

                    void Set(string key, nint value)
                    {
                        if (Api.PyDict_SetItemString(named, key, value) != 0) throw Frame.Failed();
                    }
                }
                return slots[sample.Program.Outputs[0]];
            }
        }
    }
}
