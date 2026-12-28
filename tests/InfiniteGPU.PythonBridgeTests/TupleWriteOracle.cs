using System.Runtime.InteropServices;
using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using InfiniteGPU.Runtime.PyTorch;
using static InfiniteGPU.TestHost.DelegationFixture;

namespace InfiniteGPU.PythonBridgeTests;

internal static partial class TupleWriteOracle
{
    internal const int ScanHelpers = 2;
    internal const int Count = 34;
    internal const int TotalCalls = Count + 3 * 6 + 2 * 3 + 2 * 3 + 3 * 3 + 4 * 2 + 2 + 3;
    private static long Budget(LibrarySchema schema) =>
        AtenOperations.IsSpatialKernel(schema) ||
        IsFraction(schema) || IsAdjoint(schema) || IsComponent(schema) || IsGridAdjoint(schema) || IsCell(schema) || IsCtc(schema)
            ? 32 * 1024 : 4096;

    internal static void Exercise(IRegionExecutor runtime, LibrarySchema schema)
    {
        var sample = Example(schema);
        var plan = sample.Plan(schema);
        Validate(plan, sample, schema);
        var actual = new FxRegionExecutor(runtime, default, Budget(schema)).Execute(plan, sample.Inputs, default);
        if (actual.Count != sample.Expected.Length) throw new InvalidDataException("A projected value was dropped.");
        for (int i = 0; i < actual.Count; ++i) Check(sample.Expected[i], actual[i]);
    }

    private static void Validate(FxRegion plan, Sample sample, LibrarySchema schema)
    {
        var bound = FxBinding.ForExecution(plan, sample.Inputs, Budget(schema), false, default);
        int ports = sample.Expected.Length;
        if (bound.Program.Steps.Length != (IsSelection(schema) || IsUniqueWrite(schema) ? ports : 2 * ports) ||
            bound.Program.Steps.Take(ports).Where((step, i) =>
                step.SourceIndex != i + (schema.WritesState ? ports : 0) || !ReferenceEquals(step.Contract?.Schema, schema)).Any())
            throw new InvalidDataException("A tuple projection lost its source or retained a redundant allocation.");
    }

    private static void Check(FxTensor expected, FxTensor actual)
    {
        if (actual.Type != expected.Type || !actual.Shape.AsSpan().SequenceEqual(expected.Shape) ||
            !(actual.Type == FxElementType.Float32
                ? MemoryMarshal.Cast<byte, float>(actual.Data).SequenceEqual(MemoryMarshal.Cast<byte, float>(expected.Data))
                : actual.Data.AsSpan().SequenceEqual(expected.Data)))
            throw new InvalidDataException("An operator changed the value, shape or dtype of a destination.");
    }

    internal enum Group { Tuples, Objectives, Histograms, Margins, FractionalPools, Selections, Adjoints, Components, Moments, GridGradients, RunSelections, SlowOutput, Cells, Ctc, Stages, PackedRows, UniqueWrites, ScanHelpers, Spatial }

    internal static bool Separate(LibrarySchema schema) =>
        schema.Name is AtenOperations.LayerPack or AtenOperations.LayerState ||
        AtenOperations.ForwardLayer(schema.Name) != null ||
        AtenOperations.IsLayerWrapper(schema.Name) ||
        schema.Name == AtenOperations.FusedDropout ||
        AtenOperations.IsBatchWrapper(schema) ||
        AtenOperations.IsScanHelper(schema) ||
        AtenOperations.IsSpatialKernel(schema) ||
        AtenOperations.IsPackedSequence(schema) || IsUniqueWrite(schema) ||
        IsHistogram(schema) || IncludesObjective(schema) || IsMargin(schema) || IsFraction(schema) ||
        IsSelection(schema) || IsAdjoint(schema) || IsComponent(schema) || IsMoment(schema) || IsGridAdjoint(schema) ||
        IsCell(schema) || IsCtc(schema) || IsBatchStage(schema);

    internal static void Run(string runtime, string model, Group group = Group.Tuples)
    {
        using var requests = Console.OpenStandardOutput();
        using var responses = Console.OpenStandardInput();
        var executor = new FxPipeExecutor(requests, responses);
        using var session = new PyTorchSession(runtime, model, Convert.FromHexString(Digest), executor, default);
        using var scope = new Frame();
        var torch = scope.Import("torch");
        var aten = scope.Attr(scope.Attr(torch, "ops"), "aten");
        var clone = scope.Attr(scope.Attr(aten, "clone"), "default");
        var create = scope.Attr(scope.Attr(aten, "new_zeros"), "default");
        var get = scope.Attr(scope.Import("operator"), "getitem");
        var compiler = new FxCompiler(scope, torch);
        RejectRunningBuffers(false, true);
        RejectRunningBuffers(true, false);
        RejectRunningBuffers(true, true);
        Console.Error.WriteLine("PASS 3 training batch graphs refused before a running buffer could be read or changed.");

        void RejectRunningBuffers(bool mean, bool variance)
        {
            using var f = new Frame();
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var operation = f.Attr(f.Attr(aten, "native_batch_norm"), "default");
            var input = f.Invoke(graph, "placeholder", f.String("input"));
            var first = f.Invoke(graph, "placeholder", f.String("first"));
            var second = f.Invoke(graph, "placeholder", f.String("second"));
            var builtins = f.Import("builtins");
            var none = f.Attr(builtins, "None");
            var eps = f.Invoke(builtins, "float", f.String("0.125"));
            // These have the same compact tensor shapes as the accepted affine
            // call. Dropping None without retaining its position is unsafe.
            var node = f.Invoke(graph, "call_function", operation, f.Tuple([input, mean ? none : first,
                variance ? none : second, mean ? first : none, variance ? second : none, f.Boolean(true), eps, eps]));
            var item = f.Invoke(graph, "call_function", get, f.Tuple([node, f.Integer(0)]));
            f.Invoke(graph, "output", item);
            try { compiler.Read(f, 0, module); }
            catch (NotSupportedException) { return; }
            throw new InvalidDataException("A running buffer was rebound as a private affine operand.");
        }

        int calls = 0, values = 0, ports = 0;
        var cases = AtenOperations.Signatures.Select(id => AtenOperations.Resolve(id.Name, id.Overload)!)
            .Where(s => !MatrixOracle.Includes(s) && !MatrixOracle.IncludesQuantized(s) &&
                !MatrixOracle.RequiresPrivateProgram(s))
            .Where(s => group switch
            {
                Group.Histograms => IsHistogram(s),
                Group.Objectives => IncludesObjective(s),
                Group.Margins => IsMargin(s),
                Group.FractionalPools => IsFraction(s),
                Group.Selections => IsSelection(s) && !IsRunSelection(s),
                Group.RunSelections => IsRunSelection(s),
                Group.Adjoints => IsAdjoint(s),
                Group.SlowOutput => s is { Name: "_slow_conv2d_backward", Overload: "grad_input" },
                Group.Components => IsComponent(s),
                Group.Moments => IsMoment(s),
                Group.ScanHelpers => AtenOperations.IsScanHelper(s),
                Group.UniqueWrites => IsUniqueWrite(s),
                Group.PackedRows => AtenOperations.IsPackedSequence(s),
                Group.Spatial => AtenOperations.IsSpatialKernel(s),
                Group.Stages => IsBatchStage(s),
                Group.Ctc => IsCtc(s),
                Group.Cells => IsCell(s),
                Group.GridGradients => IsGridAdjoint(s),
                Group.Tuples => !Separate(s) && (s.WritesState && s.Outputs.Length > 1 ||
                    s.Name is "native_batch_norm" or "_native_batch_norm_legit" or "native_batch_norm_backward" ||
                    AtenOperations.Kind(s) is OperationKind.IndexedMaxPool or OperationKind.CumulativeExtrema or
                        OperationKind.OrderStatistics or OperationKind.EmbeddingBag),
                _ => throw new ArgumentOutOfRangeException(nameof(group))
            })
            .OrderBy(s => s.Signature, StringComparer.Ordinal);
        foreach (var schema in cases)
        foreach (var sample in group == Group.Tuples ? Samples(schema) :
                 IsSelection(schema) ? SelectionSamples(schema) :
                 group == Group.GridGradients ? GridAdjointSamples(schema) : new[] { Example(schema) })
        {
            Console.Error.WriteLine($"Checking tuple {schema.Name}.{schema.Overload}.");
            using var f = new Frame();
            var tensors = new Tensors(f, torch);
            var graph = f.Invoke(f.Attr(torch, "fx"), "Graph");
            var module = f.Invoke(f.Import("types"), "SimpleNamespace");
            Frame.Set(module, "graph", graph);
            var symbols = sample.Inputs.Select((_, i) => f.Invoke(graph, "placeholder", f.String($"arg{i}"))).ToArray();
            nint op = sample.NamedTuple ? f.Attr(torch, schema.Name) : sample.Functional
                ? f.Attr(f.Attr(f.Attr(torch, "nn"), "functional"), schema.Name.Replace("_with_indices", "", StringComparison.Ordinal))
                : f.Attr(f.Attr(aten, schema.Name), schema.Overload.Length == 0 ? "default" : schema.Overload);
            var symbolic = Invoke(symbols, true, out var bufferNodes);
            if (AtenOperations.IsCoordinateTuple(schema) &&
                Api.PyDict_SetItemString(f.Attr(symbolic, "meta"), "example_value",
                    f.Tuple([.. Enumerable.Repeat(symbols[0], sample.Expected.Length)])) != 0)
                throw Frame.Failed();
            nint Copy(int i)
            {
                if (AtenOperations.IsScanHelper(schema))
                    return f.Invoke(graph, "call_function", clone, f.Tuple([bufferNodes[i]]));
                var item = sample.NamedTuple
                    ? f.Invoke(graph, "call_function", f.Attr(f.Import("builtins"), "getattr"),
                        f.Tuple([symbolic, f.String(i == 0 ? "values" : "indices")]))
                    : sample.Expected.Length == 1 ? symbolic :
                    f.Invoke(graph, "call_function", get, f.Tuple([symbolic, f.Integer(i)]));
                if (IsUniqueWrite(schema))
                {
                    var format = f.Own(Api.PyDict_New());
                    if (Api.PyDict_SetItemString(format, "memory_format", f.Attr(torch, "contiguous_format")) != 0)
                        throw Frame.Failed();
                    return f.Invoke(graph, "call_function", clone, f.Tuple([item]), format);
                }
                return IsSelection(schema) ? item : f.Invoke(graph, "call_function", clone, f.Tuple([item]));
            }
            f.Invoke(graph, "output", f.Tuple([.. Enumerable.Range(0, sample.Expected.Length).Select(Copy)]));
            var plan = compiler.Read(f, calls, module);
            Validate(plan.Region, sample, schema);
            var inputs = sample.Inputs.Select(tensors.Write).ToArray();
            var native = Invoke(inputs, false, out var destinations);
            if (sample.Expected.Length == 1) native = f.Tuple([native]);
            var result = executor.Execute(plan.Region, sample.Inputs, default);
            if (IsSelection(schema) || IsUniqueWrite(schema))
            {
                var binding = FxBinding.ForExecution(plan.Region, sample.Inputs, Budget(schema), false, default);
                binding.ValidateOutputs(result);
                result = binding.ForInterpreter(result);
            }
            if (!plan.TupleResult || Frame.Count(native) != sample.Expected.Length || result.Count != Frame.Count(native))
                throw new InvalidDataException("Missing results in a multi-destination operator.");
            int budget = 1 << 20;
            for (int i = 0; i < sample.Inputs.Length; ++i) Check(sample.Inputs[i], tensors.Read(inputs[i], ref budget));
            for (int i = 0; i < result.Count; ++i)
            {
                var item = f.Item(native, i);
                var expected = IsSelection(schema)
                    ? CheckSelectionResult(f, torch, tensors, item, result[i], ref budget)
                    : tensors.Read(f.Invoke(item, "contiguous"), ref budget);
                Check(sample.Expected[i], expected);
                if (schema.WritesState) Check(expected, tensors.Read(f.Invoke(destinations[i], "contiguous"), ref budget));
                Check(expected, result[i]);
                values += expected.Data.Length / (expected.Type is FxElementType.Float32 or FxElementType.Int32 ? 4 :
                    expected.Type == FxElementType.Bool ? 1 : sizeof(long));
                ++ports;
            }
            ++calls;

            nint Invoke(nint[] args, bool expression, out nint[] buffers)
            {
                var keywords = f.Own(Api.PyDict_New());
                if (sample.Functional && (sample.Expected.Length > 1 || sample.ScalarSize))
                    Set(keywords, "return_indices", f.Boolean(sample.Expected.Length > 1));
                buffers = schema.WritesState ? new nint[sample.Expected.Length] : [];
                for (int i = 0; i < buffers.Length; ++i)
                {
                    var item = Destination(sample, schema, i);
                    var options = f.Own(Api.PyDict_New());
                    if (item.Type == FxElementType.Int64) Set(options, "dtype", f.Attr(torch, "int64"));
                    if (item.Type == FxElementType.Int32) Set(options, "dtype", f.Attr(torch, "int32"));
                    if (item.Type == FxElementType.Bool) Set(options, "dtype", f.Attr(torch, "bool"));
                    var shape = f.Tuple([.. item.Shape.Select(f.Integer)]);
                    buffers[i] = Call(create, f.Tuple([args[0], shape]), options);
                }
                var operands = sample.Operands;
                for (int i = 1; i < schema.Inputs.Length; ++i)
                {
                    var port = schema.Inputs[i];
                    if (AtenOperations.IsScanHelper(schema)) Set(keywords, port.Name, buffers[i - 1]);
                    else if (port.Out) Set(keywords, port.Name, buffers[i - schema.Inputs.Length + buffers.Length]);
                    else if (schema.Name is "native_batch_norm" or "native_batch_norm_backward" or "batch_norm_update_stats" or
                             "batch_norm_gather_stats" or "batch_norm_gather_stats_with_counts" &&
                             port.Name is "running_mean" or "running_var")
                        Set(keywords, port.Name, f.Attr(f.Import("builtins"), "None"));
                    else if (schema.Name == "batch_norm_gather_stats_with_counts" && port.Name == "counts")
                        Set(keywords, port.Name, args[operands[i - 2]]);
                    else if (schema.Name == "native_batch_norm_backward" && port.Name is "save_mean" or "save_invstd")
                        Set(keywords, port.Name, args[operands[i - 2]]);
                    else if (schema.Name == "_histogramdd_from_bin_tensors")
                    {
                        if (port.List) Set(keywords, port.Name, f.Tuple(args[1..]));
                        else if (port.Name != "weight") throw new InvalidDataException("Unexpected histogram operand.");
                    }
                    else if (i < operands.Length) Set(keywords, port.Name, args[operands[i]]);
                    else if (schema.Name == "embedding_bag" && schema.Overload == "padding_idx" &&
                             port.Name == "per_sample_weights")
                        Set(keywords, port.Name, f.Attr(f.Import("builtins"), "None"));
                }
                foreach (var option in sample.Arguments.Values)
                    Set(keywords, option.Name, option switch
                    {
                        AtenType { Value: ScalarType.Int64 } => f.Attr(torch, "int64"),
                        AtenNone => f.Attr(f.Import("builtins"), "None"),
                        AtenFlag flag => f.Boolean(flag.Value),
                        AtenInteger integer => f.Integer(checked((int)integer.Value)),
                        AtenIntegers { Name: "output_mask" or "mask" } flags =>
                            f.Tuple([.. flags.Values.Select(v => f.Boolean(v == 1))]),
                        AtenIntegers list => f.Tuple([.. list.Values.Select(v => f.Integer(checked((int)v)))]),
                        AtenNumber number => f.Invoke(f.Import("builtins"), "float",
                            f.String(number.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture))),
                        _ => throw new InvalidDataException("Unknown tuple option.")
                    });
                if (!expression && schema.Name == "_cudnn_ctc_loss")
                    return PackedAlignmentReference(f,torch,args,buffers);
                if (!expression && AtenOperations.IsSpatialKernel(schema) && schema.Name != "_convolution_double_backward")
                    return SpatialReference(f, torch, schema, args, buffers);
                if (!expression && IsBatchStage(schema) && schema.Name != "batch_norm_update_stats")
                    return StageReference(f, torch, schema, args, buffers);
                if (!expression && IsCell(schema) && schema.Name.StartsWith("_thnn_fused_", StringComparison.Ordinal))
                    return FusedCellReference(f, torch, tensors, schema, args, buffers);
                if (!expression && schema.Name == "_fused_rms_norm_backward")
                    return RmsReference(f, torch, args);
                if (!expression && schema.Name is ("linear_backward" or "matmul_backward"))
                    return ProductReference(f, torch, schema, args, buffers);
                if (AtenOperations.IsScanHelper(schema))
                {
                    var helper = Call(op, f.Tuple([args[0]]), keywords);
                    if (expression) return helper;
                    if (helper != f.Attr(f.Import("builtins"), "None"))
                        throw new InvalidDataException("A cumulative helper unexpectedly returned a tensor.");
                    return f.Tuple(buffers);
                }
                return Call(op, f.Tuple([args[0]]), keywords);

                nint Call(nint fn, nint parameters, nint options) => expression ?
                    f.Invoke(graph, "call_function", fn, parameters, options) : f.Own(Api.PyObject_Call(fn, parameters, options));
                static void Set(nint dict, string key, nint value)
                {
                    if (Api.PyDict_SetItemString(dict, key, value) != 0) throw Frame.Failed();
                }
            }
        }
        var (expectedCalls, writes) = group switch
        {
            Group.Histograms => (HistogramCases, HistogramWrites),
            Group.Objectives => (ObjectiveCases, ObjectiveWrites),
            Group.Margins => (MarginCases, MarginWrites),
            Group.FractionalPools => (FractionCases, FractionWrites),
            Group.Selections => (SelectionCalls, 0),
            Group.ScanHelpers => (ScanHelpers, ScanHelpers),
            Group.UniqueWrites => (UniqueWrites, UniqueWrites),
            Group.PackedRows => (PackedCalls, PackedWrites),
            Group.RunSelections => (RunSelectionCalls, 0),
            Group.Adjoints => (AdjointCases, AdjointWrites),
            Group.SlowOutput => (1, 1),
            Group.Components => (ComponentCalls, ComponentWrites),
            Group.Moments => (MomentCases, 0),
            Group.Spatial => (SpatialCalls, SpatialWrites),
            Group.Stages => (BatchStageCalls, StageWrites),
            Group.Ctc => (CtcCalls, CtcWrites),
            Group.Cells => (CellCalls, CellsWrites),
            Group.GridGradients => (GridAdjointCalls, GridAdjointWrites * 8),
            Group.Tuples => (TotalCalls, Count),
            _ => throw new ArgumentOutOfRangeException(nameof(group))
        };
        if (calls != expectedCalls) throw new InvalidDataException($"Missing {group} coverage.");
        Console.Error.WriteLine($"PASS {group}, {calls} FX/IPC calls, {writes} private writes, {ports} outputs and {values} exact values vs PyTorch and independent fixtures.");
    }
}
