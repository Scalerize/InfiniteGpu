using System.Collections.Frozen;
using TensorSequence = InfiniteGPU.Compute.Operators.TensorSequence<int>;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using InfiniteGPU.Runtime;
using static InfiniteGPU.PythonBridge.CPython.Api;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

internal sealed record FxPlan(FxRegion Region, int ArgumentCount, int[] TensorArguments, bool TupleResult)
{
    internal DimensionNames?[]? OutputNames { get; init; }
    // Kept only in this sender's cache, separate from the tensor program on the wire.
    internal SenderDiagnostic[]? Prefix { get; init; }

    internal void EmitPrefix(TextWriter standard, TextWriter warnings)
    {
        if (Prefix != null)
            foreach (var command in Prefix) command.Emit(standard, warnings);
    }
}

/// <summary>Bind only reviewed functional overloads. Python object identities are pinned before loading the model.</summary>
internal sealed partial class FxCompiler
{
    private static readonly FrozenDictionary<string, FxOp> Methods =
        FxBinding.Names.ToFrozenDictionary(p => p.Value, p => p.Key, StringComparer.Ordinal);
    private readonly Dictionary<nint, FxOp> _functions = [];
    private readonly AtenDispatcher _dispatcher;
    internal AtenDispatcher Dispatcher => _dispatcher;
    internal ScalarDispatcher Scalars { get; }
    internal TensorProperties Properties { get; }
    private readonly HashSet<nint> _numberTypes;
    private readonly nint _list, _immutableList, _length;
    internal bool IsDeferred(Frame frame, nint self) => frame.Type(self) == _tuple;
    private readonly nint _integer, _float, _tuple, _slice, _getAttr, _getItem, _none, _linear, _atenLinear;
    private readonly nint _median, _nanmedian, _kthvalue;
    private readonly nint _tensor, _parameter;
    private readonly nint _index32, _index64, _compressedType, _csr, _csc, _bsr, _bsc;
    private readonly nint _sort, _topK, _min, _max, _aminmax, _cummax, _cummin;

    internal FxCompiler(Frame f, nint torch)
    {
        var builtins = f.Import("builtins");
        _integer = f.Attr(builtins, "int");
        _tensor = f.Attr(torch, "Tensor");
        _index32 = f.Attr(torch, "int32");
        _index64 = f.Attr(torch, "int64");
        _compressedType = f.Attr(torch, "float32");
        _csr = f.Attr(torch, "sparse_csr");
        _csc = f.Attr(torch, "sparse_csc");
        _bsr = f.Attr(torch, "sparse_bsr");
        _bsc = f.Attr(torch, "sparse_bsc");
        _parameter = f.Attr(f.Attr(torch, "nn"), "Parameter");
        _float = f.Attr(builtins, "float");
        _tuple = f.Attr(builtins, "tuple");
        _slice = f.Attr(builtins, "slice");
        _getAttr = f.Attr(builtins, "getattr");
        _none = f.Attr(builtins, "None");
        var operators = f.Import("operator");
        _getItem = f.Attr(operators, "getitem");
        var aten = f.Attr(f.Attr(torch, "ops"), "aten");
        var quantized = f.Attr(f.Attr(torch,"ops"),"quantized");
        (_linearPacket,_linearHalf) = HalfProducer(f,quantized,builtins,AtenOperations.LayerPackFormat);
        (_cellPacket,_cellHalf) = HalfProducer(f,quantized,builtins,"make_quantized_cell_params_fp16");
        RegisterDuals(f, aten, builtins);
        _dispatcher = new(f, torch, aten, builtins);
        Scalars = new(f, torch, aten, builtins);
        Properties = new(f, torch, aten, builtins);
        _numberTypes = [_integer, _float, f.Attr(builtins, "bool"), f.Attr(torch, "SymInt"),
            f.Attr(torch, "SymFloat"), f.Attr(torch, "SymBool")];
        _list = f.Attr(builtins, "list");
        _length = f.Attr(builtins, "len");
        _immutableList = f.Attr(f.Import("torch.fx.immutable_collections"), "immutable_list");
        _linear = f.Attr(f.Attr(f.Attr(torch, "nn"), "functional"), "linear");
        _atenLinear = f.Attr(f.Attr(aten, "linear"), "default");
        _sort = f.Attr(torch, "sort");
        _median = f.Attr(torch, "median");
        _nanmedian = f.Attr(torch, "nanmedian");
        _kthvalue = f.Attr(torch, "kthvalue");
        _cummax = f.Attr(torch, "cummax");
        _cummin = f.Attr(torch, "cummin");
        _topK = f.Attr(torch, "topk");
        _min = f.Attr(torch, "min");
        _max = f.Attr(torch, "max");
        _aminmax = f.Attr(torch, "aminmax");
        foreach (var (name, op) in Methods)
        {
            _functions[f.Attr(torch, name)] = op;
            if (op is FxOp.Add or FxOp.Subtract or FxOp.Multiply or FxOp.Divide or FxOp.Greater or
                FxOp.GreaterOrEqual or FxOp.Less or FxOp.LessOrEqual or FxOp.Equal or FxOp.Power or
                FxOp.Abs or FxOp.Neg or FxOp.MatMul)
                _functions[f.Attr(operators, op == FxOp.Divide ? "truediv" : name)] = op;
        }
    }

    internal FxPlan Read(Frame f, int id, nint module, CancellationToken ct = default) =>
        TryRead(f, id, module, ct) ?? throw Unsupported();

    // A null plan has to be bound against the real arguments. No example value
    // becomes a constant in a dynamic graph.
    internal FxPlan? TryRead(Frame f, int id, nint module, CancellationToken ct,
        nint examples = 0, FxArguments? live = null)
    {
        var slots = new Dictionary<nint, int>();
        var scalars = new Dictionary<nint, nint>();
        var privateCollections = new HashSet<nint>();
        LayerParameters? layerParameters = null;
        List<SenderDiagnostic>? prefix = null;
        var layouts = new Dictionary<nint, TensorMetadata>();
        long sparseBytes = FxTensor.MaximumBytes;
        var dimensions = live == null ? null : new FxDimensions();
        var identities = live?.TensorKeys == null ? null : new TensorIdentities();
        Dictionary<nint, DimensionNames>? declared = null;
        var predicateInputs = live?.Predicates == null ? null : new PredicateInputs(ct);
        Dictionary<nint, (int[][] Fields, int ListStart, int ListCount)>? mixedResults = null;
        Dictionary<nint, FxForwardDual.Pair>? duals = null;
        FxForwardDual? forwardMode = null;
        Dictionary<nint, int>? ownedStores = null;
        Dictionary<nint, int>? emptyCaches = null;
        Dictionary<nint, (int Minimum, int Maximum)>? sequenceCaches = null;
        Dictionary<nint, TensorPropertyValue>? cachedShapes = null;
        var lists = new Dictionary<nint, int[]>();
        Dictionary<nint, int>? selectedProjections = null;
        var namedPairs = new Dictionary<nint, (string First, string Second)>();
        var inputs = new List<int>();
        var steps = new List<FxStep>();
        int parameter = 0;
        FxPlan? plan = null;
        // Placeholders and tuple projections do not become operations. Bound them
        // separately so an otherwise valid large graph can reach the same IPC limits.
        const int nodeLimit = TensorRegion.MaximumInputs + 2 * TensorRegion.MaximumSteps + 1;
        foreach (var node in f.Items(f.Attr(f.Attr(module, "graph"), "nodes"), nodeLimit))
        {
            ct.ThrowIfCancellationRequested();
            if (plan != null || steps.Count > TensorRegion.MaximumSteps) throw Unsupported();
            dimensions?.Propagate(inputs.Count, steps);
            string kind = Name(f.Attr(node, "op"));
            var kwargs = f.Attr(node, "kwargs");
            int named = Count(kwargs);
            if (kind == "placeholder")
            {
                if (named != 0 || steps.Count != 0 || parameter >= TensorRegion.MaximumInputs) throw Unsupported();
                // Dynamic FX graphs can have unused symbolic size arguments.
                var users = f.Attr(node, "users");
                if (Count(users) > 0)
                {
                    if (live == null && examples != 0)
                    {
                        nint example = f.Item(examples, parameter);
                        nint type = f.Type(example);
                        if (_numberTypes.Contains(type) || (type == _tensor || type == _parameter) &&
                            PyObject_IsTrue(f.Invoke(example, "has_names")) != 0) return null;
                    }
                    if (live != null && parameter >= live.Metadata.Length) throw Unsupported();
                    if (live != null && live.Scalars[parameter] != 0)
                        scalars.Add(node, live.Scalars[parameter]);
                    else
                    {
                        if (live != null) layouts.Add(node, live.Metadata[parameter] ?? throw Unsupported());
                        identities?.Remember(node, live!.TensorKeys![parameter], live.Metadata[parameter]?.Element);
                        if (live?.Dimensions[parameter] is { Named: true } names)
                            (declared ??= []).Add(node, names);
                        if (live?.Predicates?.TryGetValue(parameter, out var data) == true)
                            predicateInputs!.Add(node, data);
                        // A tensor used only for its dimensions does not leave the sender.
                        if (live == null || !f.Items(users, nodeLimit).All(user => PropertyOnly(user, node)))
                        {
                            if (live?.Metadata[parameter]?.IsCoo == true) throw Unsupported();
                            dimensions?.Remember(inputs.Count, live!.Dimensions[parameter]);
                            slots.Add(node, inputs.Count);
                            inputs.Add(parameter);
                        }
                    }
                }
                parameter++;
                continue;
            }

            var args = f.Attr(node, "args");
            var count = Count(args);
            if (kind == "output")
            {
                if (layerParameters != null && (!layerParameters.Consumed ||
                    steps.Any(step => step.Call?.Resolve().WritesState == true))) throw Unsupported();
                if (named != 0 || count != 1 || steps.Count == 0) throw Unsupported();
                var result = f.Item(args, 0);
                bool tuple = f.Type(result) == _tuple;
                int[] outputs = tuple ? f.Items(result, TensorRegion.MaximumOutputs).Select(Slot).ToArray() : [Slot(result)];
                if (duals != null && steps.Any(step => step.Call?.Resolve().WritesState == true))
                    throw Unsupported();
                if (!FxRegion.ValidSize(inputs.Count, steps.Count, outputs.Length) || outputs.Any(index => index < inputs.Count ||
                    steps[index - inputs.Count].Op == FxOp.Transpose2D) ||
                    outputs.Distinct().Count() != outputs.Length) throw Unsupported();
                plan = new(new FxRegion(id, inputs.Count, steps.AsReadOnly(), Array.AsReadOnly(outputs)),
                    parameter, inputs.ToArray(), tuple) { OutputNames = dimensions?.Outputs(outputs), Prefix = prefix?.ToArray() };
                continue;
            }
            var target = f.Attr(node, "target");
            if (kind == "call_function" && (target == _linearHalf || target == _linearPacket ||
                target == _cellHalf || target == _cellPacket))
            {
                (layerParameters ??= new()).Capture(f,node,args,named,slots,inputs.Count,
                    target == _cellHalf || target == _cellPacket);
                continue;
            }
            if (scalars.Count != 0)
            {
                if (kind == "call_function" && target == _getItem && count == 2 && named == 0 &&
                    scalars.TryGetValue(f.Item(args, 0), out var pair))
                {
                    var position = f.Item(args, 1);
                    position = scalars.GetValueOrDefault(position, position);
                    if (f.Type(pair) != _tuple || f.Type(position) != _integer) throw Unsupported();
                    int index = Int32(position), length = Count(pair);
                    if (length > 32 || index < -length || index >= length) throw Unsupported();
                    scalars.Add(node, f.Item(pair, index < 0 ? length + index : index));
                    continue;
                }
                Substitute(ref args, ref kwargs, count, named);
            }
            if (kind == "call_function" && _dualOperators.TryGetValue(target, out var dual))
            {
                if (live == null) return null;
                if (Count(f.Attr(node, "users")) == 0) throw Unsupported();
                var result = CompilePair(f, dual, args, kwargs, slots, layouts,
                    duals ??= [], forwardMode ??= new(inputs.Count, steps));
                if (dual.Name == "_unpack_dual")
                    (mixedResults ??= []).Add(node, ([[result.Primal], [result.Tangent]], 0, 0));
                else if (result.Tangent < 0) slots.Add(node, result.Primal);
                else duals.Add(node, result);
                continue;
            }
            if (duals != null && kind == "call_function" && count > 0 &&
                duals.TryGetValue(f.Item(args, 0), out var leftDual))
            {
                if (named != 0 || !_dualArithmetic.TryGetValue(target, out var arithmetic) &&
                    !_functions.TryGetValue(target, out arithmetic)) throw Unsupported();
                if (count == 1) duals.Add(node, forwardMode!.Unary(arithmetic, leftDual));
                else if (count == 2 && duals.TryGetValue(f.Item(args, 1), out var rightDual))
                    duals.Add(node, forwardMode!.Binary(arithmetic, leftDual, rightDual));
                else throw Unsupported();
                continue;
            }
            if (kind == "call_method" && Name(target) == "untyped_storage")
            {
                if (named != 0 || count != 1 || Count(f.Attr(node, "users")) != 1) throw Unsupported();
                // Preserve only the tensor slot. Never retrieve a pointer, storage object or device handle.
                (ownedStores ??= []).Add(node, Slot(f.Item(args, 0)));
                continue;
            }
            if (kind == "call_function" && _dispatcher.StorageAssignment(target) is { } assignment)
            {
                bool dataWrite = assignment.Name == "set_data";
                bool explicitOut = assignment.Inputs[^1].Out;
                bool offset = assignment.Overload.Contains("storage_offset", StringComparison.Ordinal);
                if (named != (explicitOut ? 1 : 0) || (offset ? count is not (4 or 5) : count != 2) ||
                    dataWrite && Count(f.Attr(node, "users")) != 0) throw Unsupported();
                int self = Slot(f.Item(args, 0));
                int owner;
                if (dataWrite) owner = Slot(f.Item(args, 1));
                else if (ownedStores == null || !ownedStores.Remove(f.Item(args, 1), out owner)) throw Unsupported();
                int[] operands = explicitOut ? [self, owner, Slot(PyDict_GetItemString(kwargs, "out"))] : [self, owner];
                AtenArguments attributes = new();
                if (offset)
                {
                    if (f.Type(f.Item(args, 2)) != _integer) throw Unsupported();
                    attributes = new(new AtenInteger("storage_offset", Int64(f.Item(args, 2))),
                        new AtenIntegers("size", StorageShape(f.Item(args, 3))),
                        new AtenIntegers("stride", count == 5 ? StorageShape(f.Item(args, 4)) : []));
                }
                attributes.Validate(assignment);
                int next = inputs.Count + steps.Count;
                steps.Add(new(FxOp.Aten, self, Call: new(assignment.Name, assignment.Overload, operands, attributes)));
                if (assignment.WritesState) Replace(new() { [explicitOut ? operands[^1] : self] = next });
                if (!dataWrite) slots.Add(node, next);
                continue;
            }
            // A jagged min/max cache is zeros([length, 0]). Elide only a
            // literal, single-use witness passed to that exact constructor.
            if (kind == "call_function" && named == 0 && count == 1 && _dispatcher.ExactDefault(target, "zeros"))
            {
                var dimensionsArg = f.Item(args, 0);
                var container = f.Type(dimensionsArg);
                if ((container == _tuple || container == _list || container == _immutableList) &&
                    Count(dimensionsArg) == 2 && f.Type(f.Item(dimensionsArg, 0)) == _integer &&
                    f.Type(f.Item(dimensionsArg, 1)) == _integer && Int64(f.Item(dimensionsArg, 1)) == 0)
                {
                    int lengthHint = Int32(f.Item(dimensionsArg, 0));
                    if (Count(f.Attr(node, "users")) != 1 || lengthHint < 0)
                        throw Unsupported();
                    (emptyCaches ??= []).Add(node, lengthHint);
                    continue;
                }
            }
            if (emptyCaches != null && kind == "call_function" && named == 0 && count == 7 &&
                _dispatcher.ExactDefault(target, "_nested_view_from_jagged"))
            {
                if (f.Item(args, 3) != _none || f.Type(f.Item(args, 4)) != _integer || Int64(f.Item(args, 4)) != 1 ||
                    !emptyCaches.Remove(f.Item(args, 5), out int shortest) ||
                    !emptyCaches.Remove(f.Item(args, 6), out int longest) || shortest > longest) throw Unsupported();
                (sequenceCaches ??= []).Add(node, (shortest, longest));
                args = f.Tuple([f.Item(args, 0), f.Item(args, 1), f.Item(args, 2)]);
                count = 3;
            }
            // Training calls and histogram grids can return tensors and tensor lists. Resolve each level
            // statically instead of running a Python indexing callback.
            if (mixedResults != null && kind == "call_function" && named == 0 && target == _getItem && count == 2 &&
                mixedResults.TryGetValue(f.Item(args, 0), out var mixed))
            {
                var portValue = f.Item(args, 1);
                if (f.Type(portValue) != _integer) throw Unsupported();
                int portIndex = Int32(portValue);
                if (portIndex < 0) portIndex += mixed.Fields.Length;
                if ((uint)portIndex >= mixed.Fields.Length) throw Unsupported();
                if ((uint)(portIndex - mixed.ListStart) < mixed.ListCount) lists.Add(node, mixed.Fields[portIndex]);
                else slots.Add(node, mixed.Fields[portIndex].Single());
                continue;
            }
            // Only literal tensor lists or projections already proved in this FX graph.
            // Never call a Python container hook or infer len(list) from a tensor dimension.
            if (kind == "call_function" && named == 0 &&
                (target == _length && count == 1 || target == _getItem && count == 2) &&
                TensorList(f.Item(args, 0)) is { } sequence)
            {
                if (target == _length) scalars.Add(node, f.Integer(sequence.Count));
                else
                {
                    var position = f.Item(args, 1);
                    if (f.Type(position) != _integer) throw Unsupported();
                    slots.Add(node, sequence.At(Int64(position)));
                }
                continue;
            }
            if (Properties.Identify(f, kind, target, args, kwargs) is { } property)
            {
                if (property.Name == "_sparse_compressed_tensor_with_dims")
                {
                    var descriptor = CompressedAllocation(f, node, args, kwargs, sparseBytes);
                    sparseBytes -= descriptor.ReservedSparseBytes;
                    layouts.Add(node, descriptor);
                    continue;
                }
                if (property.Name is "_nested_get_min_seqlen" or "_nested_get_max_seqlen")
                {
                    if (count != 1 || named != 0 || sequenceCaches == null ||
                        !sequenceCaches.TryGetValue(f.Item(args, 0), out var cache) ||
                        !slots.TryGetValue(f.Item(args, 0), out int jaggedSlot) || jaggedSlot < inputs.Count ||
                        steps[jaggedSlot - inputs.Count].Call is not { Map: null } constructor ||
                        Count(f.Attr(node, "users")) == 0) throw Unsupported();
                    (cachedShapes ??= []).Add(node, AtenOperations.JaggedCacheShape(property, constructor.Resolve(),
                        constructor.Arguments, cache.Minimum, cache.Maximum));
                    continue;
                }
                if (cachedShapes != null && count == 2 && named == 0 &&
                    property is { Name: "sym_size" or "size", Overload: "int" } &&
                    cachedShapes.TryGetValue(f.Item(args, 0), out var cachedShape))
                {
                    if (f.Type(f.Item(args, 1)) != _integer) throw Unsupported();
                    int cacheAxis = Int32(f.Item(args, 1));
                    if (cacheAxis < -2 || cacheAxis >= 2) throw Unsupported();
                    scalars.Add(node, f.Integer((int)cachedShape.Vector[cacheAxis < 0 ? cacheAxis + 2 : cacheAxis]));
                    continue;
                }
                if (property.Name == "_nested_get_ragged_idx")
                {
                    if (count != 1 || named != 0 || !slots.TryGetValue(f.Item(args, 0), out int slot) ||
                        slot < inputs.Count || steps[slot - inputs.Count].Call is not { Map: null } view)
                        throw Unsupported();
                    // The view remains live through its tensor projection. Its
                    // offsets, witness and dimensions are checked by FxBinding.
                    scalars.Add(node, f.Integer(AtenOperations.JaggedAxis(view.Resolve(), view.Arguments)));
                    continue;
                }
                if (live == null) return null;
                if (AtenOperations.PropertyKind(property) is { } guard && TensorAssertions.Handles(guard))
                {
                    nint dependency = _dispatcher.CheckInputs(f, property, args, kwargs, layouts, predicateInputs, ct);
                    if (dependency == 0)
                    {
                        if (property.Outputs.Length != 0 || Count(f.Attr(node, "users")) != 0) throw Unsupported();
                    }
                    else
                    {
                        // The sender has already checked the live operands. The
                        // functional ATen variant returns a fresh dependency copy.
                        int inputSlot = Slot(dependency);
                        if (property.Outputs.Length != 1 || Count(f.Attr(node, "users")) == 0 ||
                            steps.Count >= TensorRegion.MaximumSteps) throw Unsupported();
                        var tokenLayout = layouts[dependency];
                        layouts.Add(node, new(tokenLayout.Specification, tokenLayout.Strides.AsSpan(), 0));
                        slots.Add(node, inputs.Count + steps.Count);
                        steps.Add(new(FxOp.Aten, inputSlot, Call: new("clone", "", [inputSlot], new())));
                    }
                    continue;
                }
                scalars.Add(node, Properties.Evaluate(f, property, target, args, kwargs, layouts, predicateInputs, declared));
                continue;
            }
            if (kind == "call_function" && Scalars.ReadDiagnostic(f, target, args, kwargs) is { } diagnostic)
            {
                // Never hoist an effect across a tensor operation, or send model text to a provider.
                if (steps.Count != 0 || Count(f.Attr(node, "users")) != 0 || prefix?.Count >= 16) throw Unsupported();
                (prefix ??= []).Add(diagnostic);
                continue;
            }
            if (kind == "call_function" && live == null && Scalars.SpecializeQuery(target)) return null;
            if (kind == "call_function" && Scalars.TryCall(f, target, args, kwargs, out var constant, privateCollections, layouts,
                    live?.Environment, identities))
            {
                if (constant == _none)
                {
                    if (Count(f.Attr(node, "users")) != 0) throw Unsupported();
                }
                else scalars.Add(node, constant);
                continue;
            }
            if (kind == "call_function" && target == _getAttr && count == 2 && named == 0 &&
                namedPairs.TryGetValue(f.Item(args, 0), out var ports))
            {
                var name = Name(f.Item(args, 1));
                int port = name == ports.First ? 0 : name == ports.Second ? 1 : throw Unsupported();
                slots.Add(node, lists[f.Item(args, 0)][port]);
                continue;
            }
            if (kind == "call_function" && target == _getItem)
            {
                if (count != 2 || named != 0) throw Unsupported();
                if (selectedProjections != null && selectedProjections.Remove(node, out int denseProjection))
                {
                    slots.Add(node, denseProjection);
                    continue;
                }
                int source = Slot(f.Item(args, 0));
                var key = f.Item(args, 1);
                nint[] items = f.Type(key) == _tuple ? f.Items(key, 8).ToArray() : [key];
                if (items.Length == 0 || steps.Count + items.Length > TensorRegion.MaximumSteps) throw Unsupported();
                int axis = 0;
                foreach (var item in items)
                {
                    var selection = Index(f, item, source, ref axis);
                    var stepIndex = inputs.Count + steps.Count;
                    selection.Validate(stepIndex);
                    steps.Add(selection);
                    source = stepIndex;
                }
                slots.Add(node, source);
                continue;
            }
            if (kind == "call_function" &&
                _dispatcher.ReadMap(f, target, args, kwargs, slots, lists) is { } map)
            {
                if (steps.Count + map.Items.Length > TensorRegion.MaximumSteps) throw Unsupported();
                if (map.Source.WritesState && Count(f.Attr(node, "users")) != 0) throw Unsupported();
                var elements = new int[map.Items.Length];
                for (int i = 0; i < elements.Length; i++)
                {
                    var element = FxStep.MapElement(map, i);
                    elements[i] = inputs.Count + steps.Count;
                    element.Validate(elements[i]);
                    steps.Add(element);
                }
                if (!map.Source.WritesState) lists.Add(node, elements);
                else
                {
                    // Mutating ATen list functions return no tensors. Redirect all later reads
                    // together, after resolving the old operands. The emitted mutable scalar
                    // steps still require exclusive, private destinations in FxPrivateWrites.
                    bool output = map.Source.Inputs[^1].Out;
                    var replacements = new Dictionary<int, int>(elements.Length);
                    for (int i = 0; i < elements.Length; ++i)
                    {
                        var before = map.Items[i].Slots;
                        replacements.Add(output ? before[^1] : before[0], elements[i]);
                    }
                    Replace(replacements);
                }
                continue;
            }
            if (kind == "call_function" && (target == _linear || target == _atenLinear))
            {
                if (count is < 2 or > 3 || named > 1 || count + named > 3) throw Unsupported();
                nint bias = count == 3 ? f.Item(args, 2) : named == 0 ? _none : PyDict_GetItemString(kwargs, "bias");
                if (bias == 0) throw Unsupported();
                // The weight view is consumed here. Only the result can escape to Python.
                int transposed = inputs.Count + steps.Count;
                steps.Add(new(FxOp.Transpose2D, Slot(f.Item(args, 1))));
                steps.Add(new(FxOp.MatMul, Slot(f.Item(args, 0)), transposed));
                if (bias != _none) steps.Add(new(FxOp.Add, transposed + 1, Slot(bias)));
                slots.Add(node, inputs.Count + steps.Count - 1);
                continue;
            }
            FxOp? simple = kind switch
            {
                "call_method" when Methods.TryGetValue(Name(target), out var knownMethod) => knownMethod,
                "call_function" when _functions.TryGetValue(target, out var knownFunction) => knownFunction,
                "call_function" when target == _getAttr => FxOp.Transpose2D,
                _ => null
            };
            if (simple == null || count is < 1 or > 2 || named != 0 ||
                count == 2 && simple is FxOp.Max or FxOp.Min or FxOp.Product ||
                count == 2 && target != _getAttr && !slots.ContainsKey(f.Item(args, 1)) &&
                f.Type(f.Item(args, 1)) != _integer && f.Type(f.Item(args, 1)) != _float)
            {
                if (named == 0 && count == 2 && _dispatcher.IsAlignAs(kind, target))
                {
                    if (dimensions == null) return null;
                    nint other = f.Item(args, 1);
                    if (declared != null && declared.TryGetValue(other, out var axes))
                    {
                        // align_as needs the reference labels, never the values in the reference tensor.
                        var attributes = new AtenArguments(new AtenDimensionList("names", [.. axes.Labels]));
                        var align = new FxAtenCall("align_to", "", [Slot(f.Item(args, 0))], attributes);
                        slots.Add(node, dimensions.Align(align, inputs.Count, steps).Single());
                        continue;
                    }
                }
                var bound = _dispatcher.Read(f, kind, target, args, kwargs, slots, out bool valuesOnly, lists,layerParameters);
                if (bound.Call is { } layerAdjoint && AtenOperations.ForwardLayer(layerAdjoint.Name) != null)
                {
                    int fields = layerAdjoint.Resolve().Outputs.Length;
                    if (fields == 0 && Count(f.Attr(node,"users")) != 0) throw Unsupported();
                    var gradientFields = FxLayerAdjoints.Emit(layerAdjoint,inputs.Count,steps,Replace);
                    if (fields > 0) (mixedResults ??= []).Add(node,gradientFields);
                    continue;
                }
                // Named operators acquire their executable positional signature in Bind below.
                var namedSchema = FxDimensions.Named(bound);
                if (namedSchema == null && bound.Call is { } optimizerCall &&
                    (AtenOperations.IsOptimizer(optimizerCall.Resolve()) || AtenOperations.IsScaling(optimizerCall.Resolve())))
                {
                    var stateSchema = optimizerCall.Resolve();
                    if (stateSchema.Outputs.Length == 0 && Count(f.Attr(node, "users")) != 0) throw Unsupported();
                    var grouped = FxOptimizers.Emit(optimizerCall, inputs.Count, steps);
                    if (stateSchema.WritesState)
                    {
                        Replace(grouped.Updates);
                        if (stateSchema.Outputs.Length == 1) slots.Add(node, grouped.Results[0].Single());
                    }
                    else (mixedResults ??= []).Add(node, (grouped.Results, 0, stateSchema.Outputs.Count(p => p.List)));
                    continue;
                }
                DimensionNames? outputNames = null;
                if (namedSchema is { } dimensionSchema)
                {
                    if (dimensions == null) return null;
                    if (dimensionSchema.Name is "align_tensors" or "align_to" or "align_as")
                    {
                        int[] aligned = dimensions.Align(bound.Call!, inputs.Count, steps);
                        if (dimensionSchema.Name == "align_tensors") lists.Add(node, aligned);
                        else slots.Add(node, aligned.Single());
                        continue;
                    }
                    // Metadata-only mutations require an unobserved, private clone and a single consumer.
                    if (dimensionSchema.Name == "rename_" && (bound.Input < inputs.Count || count < 1 ||
                        steps[bound.Input - inputs.Count].Call is not { Name: "clone", Map: null } ||
                        Count(f.Attr(f.Item(args, 0), "users")) != 1)) throw Unsupported();
                    bound = dimensions.Bind(bound, dimensionSchema, out outputNames);
                    if (dimensionSchema.Name is "rename" or "rename_" or "refine_names" && count > 0 &&
                        layouts.TryGetValue(f.Item(args, 0), out var layoutBeforeRename))
                    {
                        layouts.Add(node, layoutBeforeRename);
                        if (outputNames.Named) (declared ??= []).Add(node, outputNames);
                    }
                }
                if (bound.Call is { Name: "slice_inverse", Slots: [_, var baseSlot] })
                {
                    if (live == null) return null;
                    if ((uint)baseSlot >= inputs.Count ||
                        live.Metadata[inputs[baseSlot]] is not { StorageOffset: 0 } layout ||
                        !layout.Read(InfiniteGPU.Compute.Operators.TensorProperty.IsContiguous).Scalar.Boolean)
                        throw Unsupported();
                }
                if (bound.Call is { } split && split.Resolve() is { } schema &&
                    (AtenOperations.IsHistogramGrid(schema) ||
                     AtenOperations.IsPartition(schema) || AtenOperations.IsListView(schema) || AtenOperations.IsCoordinateTuple(schema) ||
                     AtenOperations.IsAffineList(schema) || AtenOperations.IsGradientList(schema)))
                {
                    // Dynamo annotates a tensor-list result with example_value. Its length
                    // is only a hint, checked by the binder against every real invocation.
                    // Never read a sample tensor or execute Python to determine a size.
                    int parts;
                    if (AtenOperations.IsHistogramGrid(schema))
                    {
                        if (schema.WritesState && Count(f.Attr(node, "users")) != 0) throw Unsupported();
                        int axes;
                        if (schema.Overload == "TensorList_bins") axes = split.Slots.Length - 1;
                        else if (schema.Overload != "int_bins")
                            axes = split.Arguments.Values.OfType<AtenIntegers>().FirstOrDefault(a => a.Name == "bins")
                                ?.Values.Length ?? throw Unsupported();
                        else if (live != null && split.Slots.Length > 0 && (uint)split.Slots[0] < inputs.Count &&
                            live.Metadata[inputs[split.Slots[0]]]?.Specification.Dimensions is [_, .., var trailing])
                            axes = checked((int)trailing);
                        else
                        {
                            var hint = f.Invoke(f.Attr(node, "meta"), "get", f.String("example_value"));
                            if (hint == _none && live == null) return null;
                            if (f.Type(hint) != _tuple || Count(hint) != 2) throw Unsupported();
                            var vector = f.Item(hint, 1);
                            if (f.Type(vector) != _tuple && f.Type(vector) != _list) throw Unsupported();
                            axes = Count(vector);
                        }
                        if (axes is < 1 or > 8) throw Unsupported();
                        parts = axes + (schema.Name == "histogramdd" ? 1 : 0);
                    }
                    else if (AtenOperations.IsGradientList(schema))
                        parts = AtenOperations.GradientListLength(schema, split.Arguments, split.Slots.Length);
                    else if (AtenOperations.IsListView(schema)) parts = AtenOperations.ViewCount(schema, split.Slots.Length);
                    else if (AtenOperations.IsCoordinateTuple(schema) && live != null && split.Slots.Length == 1 &&
                        (uint)split.Slots[0] < inputs.Count && live.Metadata[inputs[split.Slots[0]]] is { } coordinateInput)
                        parts = coordinateInput.Specification.Dimensions.Length;
                    else if (AtenOperations.IsAffineList(schema))
                    {
                        if (schema.WritesState && Count(f.Attr(node, "users")) != 0) throw Unsupported();
                        parts = AtenOperations.AffineListLength(schema, split.Slots.Length);
                    }
                    else if (schema.WritesState)
                    {
                        if (Count(f.Attr(node, "users")) != 0) throw Unsupported();
                        parts = split.Slots.Length - 1;
                    }
                    else
                    {
                        var meta = f.Attr(node, "meta");
                        var sample = f.Invoke(meta, "get", f.String("example_value"));
                        if (sample == _none) sample = f.Invoke(meta, "get", f.String("val"));
                        if (sample == _none && AtenOperations.IsCoordinateTuple(schema))
                        {
                            if (live == null) return null;
                            throw Unsupported();
                        }
                        parts = sample == _none ? AtenOperations.KnownPartitionCount(schema, split.Arguments) : Count(sample);
                    }
                    if (parts <= 0 || parts > TensorRegion.MaximumSteps - steps.Count) throw Unsupported();
                    var pieces = bound.PartitionResults(parts);
                    int first = inputs.Count + steps.Count;
                    for (int port = 0; port < parts; ++port) pieces[port].Validate(first);
                    dimensions?.Remember(first, outputNames, parts);
                    steps.AddRange(pieces);
                    if (schema.WritesState)
                    {
                        var replacements = new Dictionary<int, int>(parts);
                        for (int port = 0; port < parts; ++port)
                            if (!replacements.TryAdd(split.Slots[split.Slots.Length - parts + port], first + port)) throw Unsupported();
                        Replace(replacements);
                    }
                    else if (schema.Name == "histogramdd")
                        (mixedResults ??= []).Add(node, ([[first], [.. Enumerable.Range(first + 1, parts - 1)]], 1, 1));
                    else lists.Add(node, [.. Enumerable.Range(first, parts)]);
                    continue;
                }
                bound.Validate(inputs.Count + steps.Count);
                if (bound.Call is { } reduced && (reduced.Name is "_sparse_mm_reduce_impl" or
                    "_sparse_mm_reduce_impl_backward" or AtenOperations.WeightQuantization || AtenOperations.ProjectsAttention(reduced.Name)))
                {
                    // Only emit statically observed dense ports. Other members of the
                    // native tuple can be undefined or implementation-specific state.
                    var uses = f.Attr(node, "users");
                    if (Count(uses) == 0) throw Unsupported();
                    int arity = reduced.Resolve().Outputs.Length;
                    var readers = new List<(nint Node, int Port)>();
                    foreach (var reader in f.Items(uses, nodeLimit))
                    {
                        var access = f.Attr(reader, "args");
                        if (Name(f.Attr(reader, "op")) != "call_function" || f.Attr(reader, "target") != _getItem ||
                            Count(access) != 2 || f.Item(access, 0) != node || Count(f.Attr(reader, "kwargs")) != 0 ||
                            f.Type(f.Item(access, 1)) != _integer) throw Unsupported();
                        int port = Int32(f.Item(access, 1));
                        if (port < 0) port += arity;
                        if (reduced.Name switch
                        {
                            "_sparse_mm_reduce_impl" => port != 0,
                            "_sparse_mm_reduce_impl_backward" => port != 1,
                            _ => port is not (0 or 1)
                        }) throw Unsupported();
                        readers.Add((reader, port));
                    }
                    if (reduced.Name == AtenOperations.WeightQuantization)
                    {
                        bool weights = readers.Any(reader => reader.Port == 0);
                        bool offsets = readers.Any(reader => reader.Port == 1);
                        if (steps.Count + 1 + (weights ? 1 : 0) + (offsets ? 1 : 0) > TensorRegion.MaximumSteps)
                            throw Unsupported();
                        int affineSlot = inputs.Count + steps.Count;
                        steps.Add(bound);
                        if (offsets) steps.Add(bound with { Call = reduced with { Output = 1 } });
                        int rawSlot = inputs.Count + steps.Count;
                        if (weights)
                            steps.Add(new(FxOp.Aten, affineSlot, Call: new("int_repr", "", [affineSlot], new())));
                        foreach (var use in readers)
                            (selectedProjections ??= []).Add(use.Node, use.Port == 0 ? rawSlot : affineSlot + 1);
                        continue;
                    }
                    // Ascending order lets the shared kernel produce both results in a single pass.
                    foreach (int port in readers.Select(r => r.Port).Distinct().Order())
                    {
                        if (steps.Count >= TensorRegion.MaximumSteps) throw Unsupported();
                        foreach (var use in readers)
                            if (use.Port == port) (selectedProjections ??= []).Add(use.Node, inputs.Count + steps.Count);
                        steps.Add(bound with { Call = reduced with { Output = port } });
                    }
                    continue;
                }
                if (!valuesOnly && bound.Call is { } call && bound.TupleResults() is { } projections)
                {
                    if (steps.Count + projections.Length > TensorRegion.MaximumSteps) throw Unsupported();
                    int first = inputs.Count + steps.Count;
                    if (AtenOperations.IsScanHelper(call.Resolve()))
                    {
                        if (Count(f.Attr(node, "users")) != 0 || call.Slots.Length != 3 ||
                            call.Slots[1] == call.Slots[2] || projections.Length != 2) throw Unsupported();
                        // The native helper returns None. Only reads of its two
                        // original, independently owned destinations are observable.
                        Replace(new() { [call.Slots[1]] = first, [call.Slots[2]] = first + 1 });
                        steps.AddRange(projections);
                        continue;
                    }
                    lists.Add(node, [.. Enumerable.Range(first, projections.Length)]);
                    // Bound Torch functions and Tensor methods also expose named
                    // projections. Exact ATen overloads return a plain tuple.
                    if (target == _sort || target == _topK || target == _min || target == _max ||
                        target == _median || target == _nanmedian || target == _kthvalue ||
                        target == _cummax || target == _cummin ||
                        kind == "call_method" && call.Name is "sort" or "topk" or "min" or "max" or "cummax" or "cummin" or
                            "median" or "nanmedian" or "kthvalue")
                        namedPairs.Add(node, ("values", "indices"));
                    else if (target == _aminmax || kind == "call_method" && call.Name == "aminmax")
                        namedPairs.Add(node, ("min", "max"));
                    dimensions?.Remember(first, outputNames, projections.Length);
                    steps.AddRange(projections);
                }
                else
                {
                    dimensions?.Remember(inputs.Count + steps.Count, outputNames);
                    slots.Add(node, inputs.Count + steps.Count);
                    steps.Add(bound);
                }
                continue;
            }
            var left = f.Item(args, 0);
            var right = count == 2 ? f.Item(args, 1) : 0;
            if (target == _getAttr && (right == 0 || Name(right) != "T")) throw Unsupported();
            FxOp op = simple.Value;
            FxStep step;
            if (op == FxOp.Transpose2D || right == 0)
                step = new(op, Slot(left));
            else if (op is FxOp.Sum or FxOp.Mean or FxOp.Softmax or FxOp.LogSoftmax)
            {
                if (f.Type(right) != _integer) throw Unsupported();
                step = new(op switch { FxOp.Sum => FxOp.SumAxis, FxOp.Mean => FxOp.MeanAxis, _ => op },
                    Slot(left), Scalar: Int32(right));
            }
            else if (slots.TryGetValue(right, out int other))
            {
                if (slots.TryGetValue(left, out int first))
                    step = new(op, first, other);
                else if (op is FxOp.Multiply or FxOp.Add)
                    step = new(op, other, Scalar: Literal(f, left));
                else throw Unsupported();
            }
            else
            {
                step = new(op, Slot(left), Scalar: Literal(f, right));
            }
            step.Validate(inputs.Count + steps.Count);
            slots.Add(node, inputs.Count + steps.Count);
            steps.Add(step);
        }
        if (emptyCaches is { Count: > 0 } || ownedStores is { Count: > 0 }) throw Unsupported();
        return plan ?? throw Unsupported();

        long[] StorageShape(nint item)
        {
            var container = f.Type(item);
            if (container != _tuple && container != _list && container != _immutableList || Count(item) > 1)
                throw Unsupported();
            if (Count(item) == 0) return [];
            var number = f.Item(item, 0);
            return f.Type(number) == _integer ? [Int64(number)] : throw Unsupported();
        }

        TensorSequence? TensorList(nint value)
        {
            if (lists.TryGetValue(value, out var group)) return new([.. group]);
            nint type = f.Type(value);
            if (type != _tuple && type != _list && type != _immutableList) return null;
            return new([.. f.Items(value, 64).Select(Slot)]);
        }

        bool PropertyOnly(nint user, nint parameterNode)
        {
            nint userArgs = f.Attr(user, "args"), userKeywords = f.Attr(user, "kwargs");
            var command = Name(f.Attr(user, "op"));
            var function = f.Attr(user, "target");
            var schema = Properties.Identify(f, command, function, userArgs, userKeywords);
            if (schema == null && Count(userKeywords) == 0 && Count(userArgs) == 2 &&
                f.Item(userArgs, 1) == parameterNode && f.Item(userArgs, 0) != parameterNode &&
                _dispatcher.IsAlignAs(command, function)) return true;
            if (schema == null) return command == "call_function" && Scalars.UsesTensorMetadata(function);
            if (schema.Inputs is not [.., { Name: "dep_token" } port]) return true;
            nint source = Count(userArgs) > port.Position ? f.Item(userArgs, port.Position) :
                PyDict_GetItemString(userKeywords, port.Name);
            return parameterNode != source;
        }

        nint SubstituteValue(nint item)
        {
            if (scalars.TryGetValue(item, out var value)) return value;
            var type = f.Type(item);
            if (type != _tuple && type != _list && type != _immutableList) return item;
            int length = Count(item);
            if (length > 32) return item;
            nint[]? replaced = null;
            for (int i = 0; i < length; ++i)
            {
                if (scalars.TryGetValue(f.Item(item, i), out var part))
                {
                    replaced ??= f.Items(item, 32).ToArray();
                    replaced[i] = part;
                }
            }
            return replaced == null ? item : f.Tuple(replaced);
        }

        void Replace(Dictionary<int, int> replacements)
        {
            foreach (var (key, slot) in slots)
                if (replacements.TryGetValue(slot, out var updated)) slots[key] = updated;
            foreach (var group in lists.Values)
                for (int i = 0; i < group.Length; i++)
                    if (replacements.TryGetValue(group[i], out var updated)) group[i] = updated;
        }

        void Substitute(ref nint args, ref nint kwargs, int count, int named)
        {
            // Only scalar and shape-vector literals. Never index a tensor or call a model-defined accessor.
            if (count > TensorRegion.MaximumInputs || named > 64) throw Unsupported();
            if (count > 0)
            {
                nint[]? replaced = null;
                for (int i = 0; i < count; ++i)
                {
                    var item = f.Item(args, i);
                    var value = SubstituteValue(item);
                    if (value != item)
                    {
                        if (replaced == null)
                        {
                            replaced = new nint[count];
                            for (int j = 0; j < i; ++j) replaced[j] = f.Item(args, j);
                        }
                        replaced[i] = value;
                    }
                    else if (replaced != null) replaced[i] = item;
                }
                if (replaced != null) args = f.Tuple(replaced);
            }
            if (named == 0) return;
            nint updated = f.Own(PyDict_New());
            foreach (var key in f.Items(kwargs, 64))
            {
                string name = Name(key);
                if (name.Contains('\0')) throw Unsupported();
                var item = PyDict_GetItemString(kwargs, name);
                if (item == 0 || PyDict_SetItemString(updated, name, SubstituteValue(item)) != 0)
                    throw Failed();
            }
            kwargs = updated;
        }

        int Slot(nint value) => slots.TryGetValue(value, out var slot) ? slot : throw Unsupported();
    }

    // Only Python integer and basic slice literals. A selected integer drops its
    // axis, so the next literal addresses the same position in the reduced tensor.
    private FxStep Index(Frame f, nint item, int source, ref int axis)
    {
        var type = f.Type(item);
        var dim = new AtenInteger("dim", axis);
        if (type == _integer)
            return new(FxOp.Aten, source, Call: new("select", "int", [source],
                new(dim, new AtenInteger("index", Int32(item)))));
        if (type != _slice) throw Unsupported();
        axis++;
        return new(FxOp.Aten, source, Call: new("slice", "Tensor", [source], new(dim,
            Part("start", "start", 0), Part("stop", "end", long.MaxValue), Part("step", "step", 1))));

        AtenInteger Part(string member, string name, long fallback)
        {
            var value = f.Attr(item, member);
            return new(name, value == _none ? fallback : f.Type(value) == _integer ? Int64(value) : throw Unsupported());
        }
    }

    private float Literal(Frame frame, nint value)
    {
        var type = frame.Type(value);
        if (type == _integer) return AtenOperations.FloatLiteral(new AtenInteger("other", Int32(value)));
        if (type == _float) return AtenOperations.FloatLiteral(new AtenNumber("other", PyFloat_AsDouble(value)));
        throw Unsupported();
    }

    private static NotSupportedException Unsupported() => new("Unsupported FX operation, value or side effect.");
}
