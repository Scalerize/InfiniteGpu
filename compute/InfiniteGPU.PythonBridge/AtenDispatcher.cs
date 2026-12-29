using InfiniteGPU.Compute.Operators;
using InfiniteGPU.Formats.PyTorch;
using InfiniteGPU.PythonBridge.CPython;
using static InfiniteGPU.PythonBridge.CPython.Api;
using static InfiniteGPU.PythonBridge.CPython.Frame;

namespace InfiniteGPU.PythonBridge;

/// <summary>Bind only functions captured from the trusted runtime, using their pinned ATen overloads.</summary>
internal sealed partial class AtenDispatcher
{
    private readonly Dictionary<nint, (string Name, string Overload)[]> _functions = [];
    private readonly HashSet<nint> _exact = [];
    private readonly Dictionary<string, (string Name, string Overload)[]> _methods = new(StringComparer.Ordinal);
    private readonly Dictionary<nint, (string Argument, int Position)> _functionalOptions = [];
    private readonly nint _integer, _float, _boolean, _float32, _int64Type, _boolType, _none, _str, _tuple, _list, _isInstance;
    private readonly nint _einsum, _ellipsis, _embedding, _batchNorm, _instanceNorm, _groupNorm, _interpolate;
    private readonly nint _preserveFormat, _cdist, _strided, _deviceType, _defaultType, _defaultDevice;
    private readonly nint _contiguousFormat;
    private readonly nint _tensorDot, _chainProduct;
    private readonly nint _int32Type, _complex64Type, _bfloat16Type;
    private readonly nint _complex;
    private readonly nint _float16Type;
    private readonly nint _byteType;
    private readonly nint _float64Type;
    private readonly nint _qint8Type, _quint8Type;
    private readonly Dictionary<nint, string> _sparseLayouts = [];
    private readonly nint _fold, _unfold, _gridSample, _affineGrid;
    private readonly nint _dropout, _alphaDropout;

    internal AtenDispatcher(Frame frame, nint torch, nint aten, nint builtins)
    {
        _integer = frame.Attr(builtins, "int");
        _float = frame.Attr(builtins, "float");
        _complex = frame.Attr(builtins, "complex");
        _boolean = frame.Attr(builtins, "bool");
        _str = frame.Attr(builtins, "str");
        _tuple = frame.Attr(builtins, "tuple");
        _list = frame.Attr(builtins, "list");
        _isInstance = frame.Attr(builtins, "isinstance");
        _none = frame.Attr(builtins, "None");
        _float32 = frame.Attr(torch, "float32");
        _boolType = frame.Attr(torch, "bool");
        _int64Type = frame.Attr(torch, "int64");
        _int32Type = frame.Attr(torch, "int32");
        _bfloat16Type = frame.Attr(torch, "bfloat16");
        _complex64Type = frame.Attr(torch, "complex64");
        _float16Type = frame.Attr(torch, "float16");
        _byteType = frame.Attr(torch, "uint8");
        _float64Type = frame.Attr(torch, "float64");
        _qint8Type = frame.Attr(torch, "qint8");
        _quint8Type = frame.Attr(torch, "quint8");
        foreach (string layout in new[] { "sparse_coo", "sparse_csr", "sparse_csc", "sparse_bsr", "sparse_bsc" })
            _sparseLayouts.Add(frame.Attr(torch, layout), layout);
        _preserveFormat = frame.Attr(torch, "preserve_format");
        _contiguousFormat = frame.Attr(torch, "contiguous_format");
        _strided = frame.Attr(torch, "strided");
        _deviceType = frame.Attr(torch, "device");
        _defaultType = frame.Attr(torch, "get_default_dtype");
        _defaultDevice = frame.Attr(torch, "get_default_device");
        _cdist = frame.Attr(torch, "cdist");
        _tensorDot = frame.Attr(torch, "tensordot");
        _chainProduct = frame.Attr(torch, "chain_matmul");
        var exists = frame.Attr(builtins, "hasattr");
        var tensor = frame.Attr(torch, "Tensor");
        var special = frame.Attr(torch, "special");
        var functional = frame.Attr(frame.Attr(torch, "nn"), "functional");
        _ellipsis = frame.Attr(builtins, "Ellipsis");
        _einsum = frame.Attr(torch, "einsum");
        _embedding = frame.Attr(functional, "embedding");
        _batchNorm = frame.Attr(functional, "batch_norm");
        _instanceNorm = frame.Attr(functional, "instance_norm");
        _groupNorm = frame.Attr(functional, "group_norm");
        _interpolate = frame.Attr(functional, "interpolate");
        _gridSample = frame.Attr(functional, "grid_sample");
        _affineGrid = frame.Attr(functional, "affine_grid");
        _fold = frame.Attr(functional, "fold");
        _unfold = frame.Attr(functional, "unfold");
        _dropout = frame.Attr(functional, "dropout");
        _alphaDropout = frame.Attr(functional, "alpha_dropout");
        foreach (string op in new[] { "binary_cross_entropy_with_logits", "soft_margin_loss", "hinge_embedding_loss",
            "margin_ranking_loss", "kl_div", "poisson_nll_loss", "cosine_embedding_loss", "triplet_margin_loss" })
            _losses.Add(frame.Attr(functional, op), op);
        _losses.Add(frame.Attr(functional, "cross_entropy"), "cross_entropy_loss");
        _losses.Add(frame.Attr(functional, "nll_loss"), "nll_loss_nd");
        foreach (string op in new[] { "l1_loss", "mse_loss", "huber_loss", "smooth_l1_loss" })
            _losses.Add(frame.Attr(functional, op), op);
        var operators = frame.Import("operator");
        foreach (var group in AtenOperations.Signatures.Concat(AtenOperations.DimensionSignatures
            .Where(s => s.Name is not ("size" or "stride"))).GroupBy(s => s.Name))
        {
            string name = group.Key;
            var available = group.ToArray();
            if (Has(tensor, name)) _methods.Add(name, available);
            if (Has(torch, name)) _functions.TryAdd(frame.Attr(torch, name), available);
            if (name is "one_hot" or "bilinear") _functions.TryAdd(frame.Attr(functional, name), available);
            if (name == "pad_sequence")
                _functions.TryAdd(frame.Attr(frame.Import("torch.nn.utils.rnn"), name), available);
            if (name is "floor_divide" or "remainder")
                _functions.TryAdd(frame.Attr(operators, name == "floor_divide" ? "floordiv" : "mod"), available);
            if (name is "__and__" or "__or__" or "__xor__")
                _functions.TryAdd(frame.Attr(operators, name == "__xor__" ? "xor" : name[2..^1]), available);
            if (name.StartsWith("special_", StringComparison.Ordinal) && Has(special, name[8..]))
                _functions.TryAdd(frame.Attr(special, name[8..]), available);
            if (name.StartsWith("linalg_", StringComparison.Ordinal))
            {
                var algebra = frame.Attr(torch, "linalg");
                if (Has(algebra, name[7..])) _functions.TryAdd(frame.Attr(algebra, name[7..]), available);
            }
            if (name.StartsWith("fft_", StringComparison.Ordinal))
            {
                var fourier = frame.Attr(torch, "fft");
                if (Has(fourier, name[4..])) _functions.TryAdd(frame.Attr(fourier, name[4..]), available);
            }
            if (name is "adaptive_max_pool1d" or "adaptive_max_pool2d" or "adaptive_max_pool3d")
            {
                var adaptive = frame.Attr(functional, name);
                _functions.TryAdd(adaptive, available);
                _functionalOptions[adaptive] = ("return_indices", 2);
            }
            if (name == "log_sigmoid" && Has(functional, "logsigmoid"))
                _functions.TryAdd(frame.Attr(functional, "logsigmoid"), available);
            if (name is ("relu" or "elu" or "celu" or "selu" or "leaky_relu" or "hardsigmoid" or "hardswish" or
                "mish" or "gelu" or "glu" or "silu" or "softplus" or "relu6" or "hardtanh" or "threshold" or
                "scaled_dot_product_attention" or "layer_norm" or "rms_norm" or
                "cosine_similarity" or "pairwise_distance" or "pdist" or
                "conv_transpose1d" or "conv_transpose2d" or "conv_transpose3d" or
                "pixel_shuffle" or "pixel_unshuffle" or "channel_shuffle" or "pad" or
                "softshrink" or "hardshrink" or "prelu" or "avg_pool1d" or "avg_pool2d" or "avg_pool3d" or
                "adaptive_avg_pool1d" or "adaptive_avg_pool2d" or "adaptive_avg_pool3d" or
                "max_pool1d" or "max_pool2d" or "max_pool3d") && Has(functional, name))
            {
                var function = frame.Attr(functional, name);
                _functions.TryAdd(function, available);
                if (name is "elu" or "celu" or "leaky_relu") _functionalOptions[function] = ("inplace", 2);
                if (name is "hardtanh" or "threshold") _functionalOptions[function] = ("inplace", 3);
                if (name is "relu" or "selu" or "hardsigmoid" or "hardswish" or "mish" or "silu" or "relu6")
                    _functionalOptions[function] = ("inplace", 1);
                if (name.StartsWith("max_pool", StringComparison.Ordinal))
                    _functionalOptions[function] = ("return_indices", 6);
            }
            if (!Has(aten, name)) continue;
            var packet = frame.Attr(aten, name);
            if (name == "_no_grad_embedding_renorm_") _functions.TryAdd(packet,available);
            foreach (var schema in available)
            {
                string overload = schema.Overload.Length == 0 ? "default" : schema.Overload;
                if (!Has(packet, overload)) continue;
                nint function = frame.Attr(packet, overload);
                _exact.Add(function);
                _functions[function] = [schema];
            }
        }

        bool Has(nint module, string name) =>
            PyObject_IsTrue(frame.Call(exists, module, frame.String(name))) == 1;
    }

    internal LibrarySchema? StorageAssignment(nint target)
    {
        if (!_exact.Contains(target) || !_functions.TryGetValue(target, out var variants) || variants.Length != 1 ||
            variants[0].Name is not ("set" or "set_" or "set_data")) return null;
        var assignment = AtenOperations.Resolve(variants[0].Name, variants[0].Overload);
        return assignment != null && AtenOperations.IsPrivateStorage(assignment) ? assignment : null;
    }

    internal bool ExactDefault(nint target, string name) =>
        _exact.Contains(target) && _functions.TryGetValue(target, out var candidates) &&
        candidates.Length == 1 && candidates[0] == (name, "");

    internal bool IsAlignAs(string kind, nint target) => kind switch
    {
        "call_method" => Name(target) == "align_as",
        "call_function" => _functions.GetValueOrDefault(target) is [{ Name: "align_as" }],
        _ => false
    };

    internal FxStep Read(Frame f, string kind, nint target, nint args, nint kwargs, Dictionary<nint, int> slots,
        Dictionary<nint, int[]>? lists = null) =>
        Read(f, kind, target, args, kwargs, slots, out _, lists);

    internal FxStep Read(Frame f, string kind, nint target, nint args, nint kwargs, Dictionary<nint, int> slots,
        out bool valuesOnly, Dictionary<nint, int[]>? lists = null,FxCompiler.LayerParameters? layers = null)
    {
        valuesOnly = false;
        if (kind == "call_function" && _exact.Contains(target) &&
            _functions[target] is [{ Name: "dequantize", Overload: "any" }])
        {
            if (Frame.Count(args) != 1 || Frame.Count(kwargs) != 0) throw Unsupported();
            nint boxed = f.Item(args, 0);
            int[] tensors = lists != null && lists.TryGetValue(boxed, out var known) ? known :
                Sequence(f, boxed) ? [.. f.Items(boxed, 64).Select(t => slots.TryGetValue(t, out int index)
                    ? index : throw Unsupported())] : throw Unsupported();
            if (tensors.Length is < 1 or > 64) throw Unsupported();
            return new(FxOp.Aten, tensors[0], Call: new("dequantize", "any", tensors, new()));
        }
        if (kind == "call_function" && _losses.TryGetValue(target, out var loss))
            return ReadLoss(f, args, kwargs, slots, loss);
        if (kind == "call_function" && (target == _gridSample || target == _affineGrid))
            return ReadGrid(f, target == _affineGrid, args, kwargs, slots);
        if (kind == "call_function" && (target == _fold || target == _unfold))
            return ReadColumns(f, target == _fold, args, kwargs, slots);
        if (kind == "call_function" && (target == _dropout || target == _alphaDropout))
        {
            Span<nint> parameters = stackalloc nint[4];
            Arguments(f, args, kwargs, ["input", "p", "training", "inplace"], parameters);
            if (!slots.TryGetValue(parameters[0], out int source) ||
                parameters[2] == 0 || f.Type(parameters[2]) != _boolean || PyObject_IsTrue(parameters[2]) != 0 ||
                parameters[3] != 0 && f.Type(parameters[3]) != _boolean) throw Unsupported();
            string operation = target == _dropout ? "dropout" : "alpha_dropout";
            if (parameters[3] != 0 && PyObject_IsTrue(parameters[3]) != 0) operation += "_";
            return new(FxOp.Aten, source, Call: new(operation, "", [source],
                new(new AtenNumber("p", Number(f, parameters[1], .5)), new AtenFlag("train", false))));
        }
        if (kind == "call_function" && target == _interpolate)
            return ReadInterpolation(f, args, kwargs, slots);
        if (kind == "call_function" && target == _tensorDot)
            return ReadTensorDot(f, args, kwargs, slots);
        if (kind == "call_function" && target == _chainProduct)
            return ReadMatrixChain(f, args, kwargs, slots);
        if (kind == "call_function" && target == _einsum)
            return ReadContraction(f, args, kwargs, slots);
        if (kind == "call_function" && target == _embedding)
            return ReadEmbedding(f, args, kwargs, slots);
        if (kind == "call_function" && target == _batchNorm)
            return ReadBatchNorm(f, args, kwargs, slots);
        if (kind == "call_function" && (target == _instanceNorm || target == _groupNorm))
            return ReadChannelNorm(f, args, kwargs, slots, target == _groupNorm);
        var signatures = kind switch
        {
            "call_function" => _functions.GetValueOrDefault(target),
            "call_method" => _methods.GetValueOrDefault(Name(target)),
            _ => null
        };
        if (signatures == null) throw new NotSupportedException("Unregistered ATen function.");
        if (kind == "call_function" && signatures[0].Name == "einsum" &&
            Count(args) > 0 && f.Type(f.Item(args, 0)) != _str &&
            signatures.Any(s => s.Overload == "sublist"))
            return ReadContraction(f, args, kwargs, slots);
        if (kind == "call_method" && signatures[0].Name is "refine_names" or "rename" or "rename_" or "align_to")
            NormalizeNames(f, signatures[0].Name, ref args, kwargs, ref signatures);
        int count = Count(args);
        int named = Count(kwargs);
        if (kind == "call_function" && !_exact.Contains(target) &&
            (signatures[0].Name == "meshgrid" && count > 0 && !Sequence(f, f.Item(args, 0)) ||
                signatures[0].Name is "cartesian_prod" or "block_diag"))
        {
            if (count is < 1 or > 64) throw Unsupported();
            args = f.Tuple([args]);
            count = 1;
        }
        if (kind == "call_function" && !_exact.Contains(target) && named == 0 &&
            (signatures[0].Name == "broadcast_tensors" ||
                count > 1 && signatures[0].Name is "atleast_1d" or "atleast_2d" or "atleast_3d"))
        {
            if (count is < 1 or > 64) throw Unsupported();
            args = f.Tuple([args]);
            count = 1;
        }
        if (kind == "call_function" && !_exact.Contains(target) && count > 1 &&
            signatures[0].Name is "ones" or "zeros" or "rand" or "randn")
        {
            if (count > 8) throw Unsupported();
            args = f.Tuple([args]);
            count = 1;
        }
        if (kind == "call_function" && _functionalOptions.TryGetValue(target, out var option))
        {
            nint value = PyDict_GetItemString(kwargs, option.Argument);
            if (count > option.Position)
            {
                if (count != option.Position + 1 || value != 0) throw Unsupported();
                value = f.Item(args, --count);
            }
            else if (value != 0) named--;
            if (value != 0 && f.Type(value) != _boolean) throw Unsupported();
            bool enabled = value != 0 && PyObject_IsTrue(value) != 0;
            if (option.Argument == "return_indices")
            {
                // ATen adaptive max pools always return a pair. The functional
                // wrapper drops the indices unless the caller asks for them.
                if (option.Position == 2) valuesOnly = !enabled;
                if (option.Position == 6 && enabled)
                    signatures = [(signatures[0].Name + "_with_indices", "")];
            }
            else if (enabled)
            {
                if (option.Argument != "inplace") throw Unsupported();
                signatures = Array.ConvertAll(signatures, static s => (s.Name + "_", s.Overload));
            }
        }
        foreach (var signature in signatures)
        {
            var schema = AtenOperations.Resolve(signature.Name, signature.Overload);
            if (schema == null || AtenOperations.Kind(schema) == null &&
                !AtenOperations.HasDimensionNames(schema.Name, schema.Overload) || AtenOperations.IsMap(schema)) continue;
            if (schema.Name == "to" && schema.Overload.StartsWith("prim_", StringComparison.Ordinal) &&
                !_exact.Contains(target)) continue;
            // Public Torch wrappers accept an out tuple instead of independent
            // destination keywords. Only admit the exact trusted ATen overload.
            // Legacy Tensor[] layers carry both packing operations in the graph.
            // FxLayerImport checks their provenance before execution.
            if (AtenOperations.IsQuantizedLayer(schema.Name) &&
                (!_exact.Contains(target) || layers == null && !AtenOperations.IsTensorListLayer(schema))) continue;
            if (schema.Name is AtenOperations.LayerPack or AtenOperations.LayerState && !_exact.Contains(target)) continue;
            if (AtenOperations.ForwardLayer(schema.Name) != null && !_exact.Contains(target)) continue;
            if ((AtenOperations.IsOptimizer(schema) || AtenOperations.IsScaling(schema)) && !_exact.Contains(target)) continue;
            if (schema.WritesState && schema.Outputs.Length > 1 && !_exact.Contains(target)) continue;
            if (schema.Inputs is [.., { Out: true }] && (kind != "call_function" || _functionalOptions.ContainsKey(target) ||
                PyDict_GetItemString(kwargs, schema.Inputs[^1].Name) == 0)) continue;
            bool variadic = kind == "call_method" && count > 2 && named == 0 &&
                schema.Name is "view" or "reshape" or "expand" or "permute" or "repeat";
            if (!variadic && count + named > schema.Inputs.Length + schema.Attributes.Length) continue;
            var operands = new List<int>();
            var values = new List<AtenArgument>();
            int seen = 0;
            bool hasCpuDevice = false;
            if (!Inputs() || !Attributes() || seen != named || (operands.Count == 0) != (schema.Inputs.Length == 0))
                continue;
            if (schema.Inputs.Length == 0 || AtenOperations.IsQuantizedAllocation(schema) ||
                AtenOperations.IsDenseAllocation(schema))
            {
                if (kind != "call_function" ||
                    !values.OfType<AtenType>().Any() && f.Call(_defaultType) != _float32 ||
                    schema.Name != AtenOperations.LayerState && !hasCpuDevice &&
                        Name(f.Attr(f.Call(_defaultDevice), "type")) != "cpu") continue;
            }
            var call = new FxAtenCall(schema.Name, schema.Overload, operands.ToArray(), new(values.ToArray()));
            // Reuse first-order derivatives only after resolving the exact overload.
            bool scalar = values is [AtenInteger { Name: "other" } or AtenNumber { Name: "other" }];
            if (!schema.WritesState && (values.Count == 0 || scalar) && operands.Count is 1 or 2)
            {
                FxOp? simple = schema.Name switch
                {
                    "sin" => FxOp.Sin, "cos" => FxOp.Cos, "square" => FxOp.Square, "exp" => FxOp.Exp,
                    "log" => FxOp.Log, "tanh" => FxOp.Tanh, "sigmoid" => FxOp.Sigmoid, "neg" => FxOp.Neg,
                    "sum" => FxOp.Sum, "mean" => FxOp.Mean, "mul" => FxOp.Multiply, "add" => FxOp.Add,
                    "sub" => FxOp.Subtract, "gt" => FxOp.Greater, "eq" => FxOp.Equal, "ge" => FxOp.GreaterOrEqual,
                    "lt" => FxOp.Less, "le" => FxOp.LessOrEqual, "isnan" => FxOp.IsNaN,
                    _ => null
                };
                if (simple.HasValue) return new(simple.Value, operands[0], operands.Count == 2 ? operands[1] : null,
                    scalar ? AtenOperations.FloatLiteral(values[0]) : null);
            }
            return new(FxOp.Aten, operands.Count == 0 ? -1 : operands[0], Call: call);

            nint Value(int position, string name)
            {
                // Tensor.where(condition, other) receives self first. The ATen operation
                // and torch.where(condition, input, other) both receive the condition first.
                if (kind == "call_method" && schema.Name == "where" && position is 0 or 1)
                    position = 1 - position;
                if (position < count) return f.Item(args, position);
                var result = PyDict_GetItemString(kwargs, name);
                if (result == 0 && name == "self" && position == 0 && kind == "call_function" && !_exact.Contains(target))
                    result = PyDict_GetItemString(kwargs, "input");
                if (result == 0 && position == 1 && !_exact.Contains(target) && AtenOperations.IsPartition(schema))
                {
                    if (schema.Name is "tensor_split" or "hsplit" or "dsplit" or "vsplit")
                        result = PyDict_GetItemString(kwargs, "indices_or_sections");
                    else if (schema.Name is "split" or "unsafe_split")
                        result = PyDict_GetItemString(kwargs, "split_size_or_sections");
                }
                if (result != 0) seen++;
                return result;
            }

            bool Inputs()
            {
                int optimizerLength = 0;
                int affineCount = 0;
                foreach (var port in schema.Inputs)
                {
                    var value = Value(port.Position, port.Name);
                    int start = operands.Count;
                    if (AtenOperations.ForwardLayer(schema.Name) != null)
                    {
                        if (port.Name == "dropout_state")
                        {
                            if (value != _none) return false;
                            continue;
                        }
                        if (value == 0 || value == _none) return false;
                    }
                    if (AtenOperations.IsLayerWrapper(schema.Name))
                    {
                        if (port.Name is "weight_buf" or "dropout_state" &&
                            (schema is not { Name:"_cudnn_rnn",Overload:"" } || value == _none ||
                                port.Name == "dropout_state" && operands.Count != 8))
                        {
                            if (value != _none) return false;
                            continue;
                        }
                        if (value == 0 || value == _none) return false;
                    }
                    if (AtenOperations.IsBatchWrapper(schema) && !port.Out &&
                        ((port.Name is "running_mean" or "running_var" && !AtenOperations.BatchUsesRunningBuffers(schema.Name))
                            ? value != _none : value == 0 || value == _none))
                        return false;
                    if (AtenOperations.DenseAttentionArity(schema.Name) != 0 &&
                        AtenOperations.DenseAttentionMetadata(port.Name))
                    {
                        if (value != _none && (value != 0 || !port.Nullable ||
                            schema.Signature?.Contains(port.Name + "=None", StringComparison.Ordinal) != true))
                            return false;
                        continue;
                    }
                    if (value == 0 || value == _none)
                    {
                        if (schema.Name is "native_batch_norm" or "_native_batch_norm_legit" or "native_batch_norm_backward" &&
                            port.Name is "weight" or "bias" or "save_mean" or "save_invstd")
                            return false;
                        if (value == _none && port.Name == "attn_bias" &&
                            AtenOperations.DenseAttentionArity(schema.Name) != 0) continue;
                        if (!port.Nullable) return false;
                        if (schema.Name is "group_norm" or "native_group_norm" or "native_group_norm_backward" or
                            "instance_norm" && port.Name is "weight" or "bias")
                            return false;
                        if (value == 0 && schema.Signature?.Contains(port.Name + "=None", StringComparison.Ordinal) != true)
                            return false;
                        continue;
                    }
                    // Dropping one optional operand must never move a running buffer into
                    // an affine slot. Running buffers may also be mutated by instance_norm.
                    if (schema.Name is "layer_norm" or "native_layer_norm" && port.Name == "bias" && operands.Count != 2)
                        return false;
                    if (schema.Name is "native_batch_norm" or "native_batch_norm_backward" or "batch_norm_update_stats" or
                        "batch_norm_gather_stats" or "batch_norm_gather_stats_with_counts" &&
                        port.Name is "running_mean" or "running_var")
                        return false;
                    if (schema.Name == "instance_norm" && port.Name is "running_mean" or "running_var") return false;
                    if ((schema.Name == "_histogramdd_from_bin_tensors" || schema.Overload == "TensorList_bins") &&
                        port.Name == "weight") return false;
                    // Length and offset vectors share a storage type but have
                    // different semantics. Only the length-based form is bound.
                    if (schema.Name is "segment_reduce" or "_segment_reduce_backward" &&
                        port.Name is "indices" or "offsets") return false;
                    if (port.Name is "min_seqlen" or "max_seqlen" && AtenOperations.IsJagged(schema)) return false;
                    if (schema.Name is "_scaled_dot_product_attention_math" or "_scaled_dot_product_attention_math_for_mps" && port.Name == "dropout_mask") return false;
                    if (AtenOperations.IsOptimizer(schema) && port.Name is "grad_scale" or "found_inf") return false;
                    if (AtenOperations.IsScaledProduct(schema.Name) && port.Nullable) return false;
                    if (!port.List)
                    {
                        if (!slots.TryGetValue(value, out int index)) return false;
                        operands.Add(index);
                    }
                    else if (lists != null && lists.TryGetValue(value, out var elements))
                    {
                        operands.AddRange(elements);
                    }
                    else
                    {
                        if (!Sequence(f, value)) return false;
                        foreach (var item in f.Items(value, 64))
                        {
                            if (!slots.TryGetValue(item, out int index)) return false;
                            operands.Add(index);
                        }
                    }
                    if (port.List && AtenOperations.IsScaledProduct(schema.Name) && operands.Count - start != 1)
                        return false;
                    if (port.List && AtenOperations.IsQuantizedLayer(schema.Name) &&
                        operands.Count - start != (port.Name == "params" ? 12 : 2))
                        return false;
                    if (port.List && schema.Name == AtenOperations.LayerPack && operands.Count - start != 4)
                        return false;
                    if (port.List && AtenOperations.ForwardLayer(schema.Name) != null &&
                        operands.Count - start != (port.Name is "hx" or "out1" ? 2 : 4)) return false;
                    if (port.List && AtenOperations.IsLayerWrapper(schema.Name) &&
                        operands.Count - start != (port.Name == "hx" ? 2 : 4)) return false;
                    if (port.List && (AtenOperations.IsOptimizer(schema) || AtenOperations.IsScaleList(schema)))
                    {
                        int laneCount = operands.Count - start;
                        if (laneCount is < 1 or > 64 || optimizerLength != 0 && optimizerLength != laneCount) return false;
                        optimizerLength = laneCount;
                    }
                    if (port.List && AtenOperations.IsAffineList(schema))
                    {
                        if (port.Out && operands.Count - start != affineCount || operands.Count == start) return false;
                        if (!port.Out) affineCount = operands.Count - start;
                    }
                    // A fixed pair of states precedes a variable number of layer parameters.
                    // Enforce its boundary before flattening the two lists into the wire format.
                    if (port.Name == "hx" && schema.Name is "lstm" or "lstm_cell" or "quantized_lstm_cell" &&
                        operands.Count - start != 2)
                        return false;
                }
                return true;
            }

            bool Attributes()
            {
                if (variadic)
                {
                    if (count > 33 || schema.Attributes[0] is not { Position: 1, List: true } list) return false;
                    var axes = new long[count - 1];
                    for (int i = 1; i < count; ++i)
                    {
                        var item = f.Item(args, i);
                        if (f.Type(item) != _integer) return false;
                        axes[i - 1] = Int32(item);
                    }
                    values.Add(new AtenIntegers(list.Name, axes));
                    return true;
                }
                foreach (var attr in schema.Attributes)
                {
                    if (attr.Position is not int position || attr.KeywordOnly && position < count) return false;
                    var value = Value(position, attr.Name);
                    if (AtenOperations.IsQuantizedLayer(schema.Name))
                    {
                        if (attr.Name == "params")
                        {
                            if (layers == null || value == 0 || !Sequence(f,value) || Count(value) is < 1 or > 15)
                                return false;
                            foreach (var item in f.Items(value,15)) operands.AddRange(layers.Consume(item));
                            values.Add(new AtenText("params",AtenOperations.LayerPackFormat));
                            continue;
                        }
                        if (attr.Name == "dtype" && value == _float16Type)
                        {
                            values.Add(new AtenType("dtype",ScalarType.Float16));
                            continue;
                        }
                    }
                    if (schema.Name == "gradient" && attr.List && value != 0 && !Sequence(f, value)) return false;
                    if (value != 0 && value != _none && AtenOperations.IsHostTransfer(schema))
                    {
                        if (attr.Name == "device")
                        {
                            if (f.Type(value) == _deviceType
                                ? Name(f.Attr(value, "type")) != "cpu" || f.Attr(value, "index") != _none
                                : f.Type(value) != _str || Name(value) != "cpu") return false;
                            values.Add(new AtenText("device", "cpu"));
                            continue;
                        }
                        if (attr.Name == "dtype" && schema.Overload is "prim_Device" or "prim_dtype")
                        {
                            if (f.Type(value) != _integer) return false;
                            values.Add(new AtenType("dtype", TorchTypeIndex.Decode(Int64(value))));
                            continue;
                        }
                    }
                    if (value == 0)
                    {
                        if (attr.Required) return false;
                        continue;
                    }
                    if (attr.Name == "output_size" && f.Type(value) == _integer &&
                        schema.Name is "adaptive_max_pool1d" or "adaptive_max_pool2d" or "adaptive_max_pool3d" &&
                        _functionalOptions.ContainsKey(target))
                    {
                        int rank = schema.Name[^2] - '0';
                        values.Add(new AtenIntegers(attr.Name, Enumerable.Repeat((long)Int32(value), rank).ToArray()));
                        continue;
                    }
                    if (target == _cdist && attr.Name == "compute_mode")
                    {
                        // torch.cdist exposes mode names. The exact ATen operator
                        // accepts optional integer codes instead. Keep those APIs separate.
                        if (f.Type(value) != _str) return false;
                        int mode = Name(value) switch
                        {
                            "use_mm_for_euclid_dist_if_necessary" => 0,
                            "use_mm_for_euclid_dist" => 1,
                            "donot_use_mm_for_euclid_dist" => 2,
                            _ => throw Unsupported()
                        };
                        values.Add(new AtenInteger(attr.Name, mode));
                        continue;
                    }
                    if (schema.Inputs.Length == 0 || AtenOperations.IsSample(schema) ||
                        AtenOperations.IsQuantizedAllocation(schema) || AtenOperations.IsDenseAllocation(schema) ||
                        schema.Name is "_resize_output" or "_resize_output_")
                    {
                        if (attr.Name == "layout" && value == _strided)
                        {
                            if (AtenOperations.IsEmptyCoo(schema)) return false;
                            continue;
                        }
                        // Only the closed LSTM pattern can consume this device
                        // marker. No CUDA allocation is made by the dispatcher.
                        if (schema.Name == AtenOperations.LayerState && attr.Name == "device")
                        {
                            if (!(f.Type(value) == _deviceType && Name(f.Attr(value,"type")) == "cuda" &&
                                    f.Attr(value,"index") == _none || f.Type(value) == _str && Name(value) == "cuda"))
                                return false;
                            values.Add(new AtenText("device","cuda"));
                            continue;
                        }
                        if (attr.Name == "device" && value != _none)
                        {
                            bool cpu = f.Type(value) == _deviceType && Name(f.Attr(value, "type")) == "cpu" ||
                                f.Type(value) == _str && Name(value) == "cpu";
                            if (!cpu) return false;
                            if (schema.Name is "_resize_output" or "_resize_output_")
                            {
                                if (f.Type(value) == _deviceType && f.Attr(value, "index") != _none) return false;
                                values.Add(new AtenText("device", "cpu"));
                            }
                            hasCpuDevice = true;
                            continue;
                        }
                        if (attr.List && attr.Name is "data" or "self")
                        {
                            if (!Sequence(f, value)) return false;
                            var items = f.Items(value, 32).ToArray();
                            if (items.Length == 0 || items.Any(item => f.Type(item) != _integer)) return false;
                            values.Add(new AtenIntegers(attr.Name, [.. items.Select(Int64)]));
                            continue;
                        }
                        if (attr.Name == "t" && schema.Overload == "float" && f.Type(value) != _float)
                            return false;
                        if (attr.Name is "s" or "t" or "fill_value" && f.Type(value) == _integer)
                        {
                            values.Add(new AtenInteger(attr.Name, Int64(value)));
                            continue;
                        }
                    }
                    if (schema.Name == "clone" && attr.Name == "memory_format" && value == _contiguousFormat)
                    {
                        values.Add(new AtenText(attr.Name, "contiguous_format"));
                        continue;
                    }
                    // Grad seeds preserve the source format. Only dense contiguous
                    // tensors are admitted, so this is the default for *_like.
                    if (attr.Name == "memory_format" && value == _preserveFormat &&
                        schema.Name is "ones_like" or "zeros_like" or "full_like" or "rand_like" or "randn_like" or "randint_like") continue;
                    if (attr.Type == "number" && f.Type(value) == _integer &&
                        (AtenOperations.IsBitwise(schema) || schema.Name is "isin" or "bucketize" or "searchsorted"))
                    {
                        values.Add(new AtenInteger(attr.Name, Int64(value)));
                        continue;
                    }
                    if (schema.Name == "_autocast_to_reduced_precision" && attr.Name is "cuda_dtype" or "cpu_dtype")
                    {
                        if (value != _float16Type) return false;
                        values.Add(new AtenType(attr.Name, ScalarType.Float16));
                        continue;
                    }
                    if ((schema.Name is "quantize_per_tensor" or "quantize_per_tensor_dynamic" or "quantize_per_channel" ||
                        AtenOperations.IsQuantizedAllocation(schema)) && attr.Name == "dtype")
                    {
                        if (value != _qint8Type && value != _quint8Type) return false;
                        values.Add(new AtenType(attr.Name, value == _qint8Type ? ScalarType.Int8 : ScalarType.UInt8));
                        continue;
                    }
                    if (attr.Name == "layout" && AtenOperations.IsSparseConstructor(schema) && value != _none)
                    {
                        if (!_sparseLayouts.TryGetValue(value, out var layout)) return false;
                        values.Add(new AtenText(attr.Name, layout));
                        continue;
                    }
                    if (attr.Type is "List[str]" or "Optional[List[str]]")
                    {
                        if (value == _none && attr.Nullable) values.Add(new AtenNone(attr.Name));
                        else if (f.Type(value) == _str && attr.Name == "dim")
                            values.Add(new AtenDimensionList(attr.Name, [Name(value)]));
                        else if (Sequence(f, value))
                        {
                            var items = f.Items(value, DimensionNames.MaximumRank).ToArray();
                            if (items.Any(item => item != _none && f.Type(item) != _str)) return false;
                            values.Add(new AtenDimensionList(attr.Name, [.. items.Select(item => item == _none ? null : Name(item))]));
                        }
                        else return false;
                        continue;
                    }
                    if (ReadAttribute(f, attr, value) is not { } parsed) return false;
                    values.Add(parsed);
                }
                return true;
            }
        }
        throw new NotSupportedException($"Unsupported ATen {signatures[0].Name} signature.");
    }

    private static void Arguments(Frame f, nint args, nint kwargs, ReadOnlySpan<string> names, Span<nint> values)
    {
        int count = Count(args), seen = 0;
        if (count > names.Length || values.Length != names.Length) throw Unsupported();
        for (int i = 0; i < names.Length; ++i)
        {
            nint named = PyDict_GetItemString(kwargs, names[i]);
            if (named != 0)
            {
                if (i < count) throw Unsupported();
                ++seen;
            }
            values[i] = i < count ? f.Item(args, i) : named;
        }
        if (seen != Count(kwargs)) throw Unsupported();
    }

    // The rank is checked against the actual tensor by ResizeCall. Reject options
    // that change sampling and scalar sizes that do not identify their spatial rank.
    private FxStep ReadInterpolation(Frame f, nint args, nint kwargs, Dictionary<nint, int> slots)
    {
        Span<nint> values = stackalloc nint[7];
        Arguments(f, args, kwargs, ["input", "size", "scale_factor", "mode", "align_corners",
            "recompute_scale_factor", "antialias"], values);
        if (!slots.TryGetValue(values[0], out int input) || values[1] == 0 || !Sequence(f, values[1]) ||
            values[2] != 0 && values[2] != _none ||
            values[3] != 0 && f.Type(values[3]) != _str) throw Unsupported();
        if (values[5] != 0 && values[5] != _none &&
            (f.Type(values[5]) != _boolean || PyObject_IsTrue(values[5]) != 0)) throw Unsupported();
        if (values[6] != 0 && f.Type(values[6]) != _boolean) throw Unsupported();
        bool antialias = values[6] != 0 && PyObject_IsTrue(values[6]) == 1;
        string mode = values[3] == 0 ? "nearest" : Name(values[3]);
        bool linear = mode is "linear" or "bilinear" or "trilinear" or "bicubic";
        if (antialias && mode is not ("bilinear" or "bicubic")) throw Unsupported();
        if (!linear && mode is not ("nearest" or "nearest-exact")) throw Unsupported();
        bool aligned = false;
        if (values[4] != 0 && values[4] != _none)
        {
            if (!linear || f.Type(values[4]) != _boolean) throw Unsupported();
            aligned = PyObject_IsTrue(values[4]) == 1;
        }
        var dimensions = new List<long>();
        foreach (nint item in f.Items(values[1], 3))
        {
            if (f.Type(item) != _integer) throw Unsupported();
            dimensions.Add(Int32(item));
        }
        if (dimensions.Count is < 1 or > 3) throw Unsupported();
        if (linear)
        {
            int spatial = mode switch { "linear" => 1, "bilinear" or "bicubic" => 2, _ => 3 };
            if (dimensions.Count != spatial || antialias && aligned) throw Unsupported();
            string method = antialias ? $"_upsample_{mode}2d_aa" : $"upsample_{mode}{spatial}d";
            return new(FxOp.Aten, input, Call: new(method, "vec", [input],
                new(new AtenIntegers("output_size", [.. dimensions]), new AtenFlag("align_corners", aligned),
                    new AtenNone("scale_factors"))));
        }
        string op = mode == "nearest" ? $"upsample_nearest{dimensions.Count}d" :
            $"_upsample_nearest_exact{dimensions.Count}d";
        return new(FxOp.Aten, input, Call: new(op, "vec", [input],
            new(new AtenIntegers("output_size", [.. dimensions]), new AtenNone("scale_factors"))));
    }

    // F.embedding has reversed arguments relative to aten.embedding and may mutate the table
    // when max_norm is set. A negative functional padding index is relative to
    // the table's length, unlike the -1 sentinel of the lower-level ATen call.
    private FxStep ReadEmbedding(Frame f, nint args, nint kwargs, Dictionary<nint, int> slots)
    {
        Span<nint> values = stackalloc nint[7];
        Arguments(f, args, kwargs, ["input", "weight", "padding_idx", "max_norm", "norm_type", "scale_grad_by_freq", "sparse"], values);
        if (!slots.TryGetValue(values[0], out int indices) ||
            !slots.TryGetValue(values[1], out int weight) ||
            values[3] != 0 && values[3] != _none ||
            values[4] != 0 && !(f.Type(values[4]) == _float && PyFloat_AsDouble(values[4]) == 2 ||
                f.Type(values[4]) == _integer && Int32(values[4]) == 2)) throw Unsupported();
        var attributes = new List<AtenArgument>();
        if (values[2] != 0 && values[2] != _none)
        {
            if (f.Type(values[2]) != _integer || Int32(values[2]) < 0) throw Unsupported();
            attributes.Add(new AtenInteger("padding_idx", Int32(values[2])));
        }
        if (values[5] != 0)
        {
            if (f.Type(values[5]) != _boolean) throw Unsupported();
            attributes.Add(new AtenFlag("scale_grad_by_freq", PyObject_IsTrue(values[5]) != 0));
        }
        if (values[6] != 0 && (f.Type(values[6]) != _boolean || PyObject_IsTrue(values[6]) != 0))
            throw Unsupported();
        return new(FxOp.Aten, weight, Call: new("embedding", "", [weight, indices], new([.. attributes])));
    }

    // The functional API orders its running statistics before the affine parameters.
    // Only the stateless, channel-affine cases have a common implementation.
    private FxStep ReadChannelNorm(Frame f, nint args, nint kwargs, Dictionary<nint, int> slots, bool grouped)
    {
        Span<nint> values = stackalloc nint[8];
        if (grouped)
            Arguments(f, args, kwargs, ["input", "num_groups", "weight", "bias", "eps"], values[..5]);
        else
            Arguments(f, args, kwargs, ["input", "running_mean", "running_var", "weight", "bias",
                "use_input_stats", "momentum", "eps"], values);
        if (!slots.TryGetValue(values[0], out int x) || !slots.TryGetValue(values[grouped ? 2 : 3], out int w) ||
            !slots.TryGetValue(values[grouped ? 3 : 4], out int b)) throw Unsupported();
        if (grouped)
        {
            if (values[1] == 0 || f.Type(values[1]) != _integer) throw Unsupported();
            return new(FxOp.Aten, x, Call: new("group_norm", "", [x, w, b],
                new(new AtenInteger("num_groups", Int32(values[1])), new AtenNumber("eps", Number(f, values[4], 1e-5)))));
        }
        if (values[1] != 0 && values[1] != _none || values[2] != 0 && values[2] != _none ||
            values[5] != 0 && (f.Type(values[5]) != _boolean || PyObject_IsTrue(values[5]) != 1)) throw Unsupported();
        return new(FxOp.Aten, x, Call: new("instance_norm", "", [x, w, b], new(new AtenFlag("use_input_stats", true),
            new AtenNumber("momentum", Number(f, values[6], .1)), new AtenNumber("eps", Number(f, values[7], 1e-5)),
            new AtenFlag("cudnn_enabled", false))));
    }

    // F.batch_norm places running statistics before the learned affine parameters. A training
    // call changes those statistics. Never delegate it as a side-effect-free operation.
    private FxStep ReadBatchNorm(Frame f, nint args, nint kwargs, Dictionary<nint, int> slots)
    {
        Span<nint> values = stackalloc nint[8];
        Arguments(f, args, kwargs, ["input", "running_mean", "running_var", "weight", "bias", "training", "momentum", "eps"], values);
        if (values[5] != 0 && (f.Type(values[5]) != _boolean || PyObject_IsTrue(values[5]) != 0))
            throw Unsupported();
        int[] operands = new int[5];
        ReadOnlySpan<int> order = [0, 3, 4, 1, 2];
        for (int i = 0; i < order.Length; ++i)
            if (!slots.TryGetValue(values[order[i]], out operands[i])) throw Unsupported();
        var attributes = new AtenArguments(new AtenFlag("training", false),
            new AtenNumber("momentum", Number(f, values[6], .1)), new AtenNumber("eps", Number(f, values[7], 1e-5)),
            new AtenFlag("cudnn_enabled", false));
        return new(FxOp.Aten, operands[0], Call: new("batch_norm", "", operands, attributes));
    }

    private double Number(Frame f, nint value, double fallback)
    {
        if (value == 0) return fallback;
        if (f.Type(value) == _integer) return Int32(value);
        return f.Type(value) == _float ? PyFloat_AsDouble(value) : throw Unsupported();
    }

    private AtenArgument? ReadAttribute(Frame f, SchemaAttribute attr, nint value)
    {
        string name = attr.Name;
        if (value == _none) return attr.Nullable ? new AtenNone(name) : null;
        var type = f.Type(value);
        if (attr.List)
        {
            if (attr.Type == "List[bool]" && name is "output_mask" or "mask" or "grad_input_mask")
            {
                if (!Sequence(f, value)) return null;
                var flags = f.Items(value,4).ToArray();
                // Exact lengths and admitted projections are checked by AtenArguments.Validate.
                if ((name == "grad_input_mask" ? flags.Length != 4 :
                    name == "mask" ? flags.Length != 2 : flags.Length is not (2 or 3 or 4)) ||
                    flags.Any(item => f.Type(item) != _boolean)) return null;
                return new AtenIntegers(name, [.. flags.Select(item => PyObject_IsTrue(item) == 1 ? 1L : 0L)]);
            }
            if (attr is { Name: "addends", Type: "Optional[List[float]]" })
            {
                if (!Sequence(f, value)) return null;
                var numbers = new List<float>();
                foreach (var item in f.Items(value, 32))
                {
                    if (f.Type(item) != _float && f.Type(item) != _integer) return null;
                    double number = f.Type(item) == _integer ? Int64(item) : PyFloat_AsDouble(item);
                    if (!double.IsFinite(number) || (float)number != number) return null;
                    numbers.Add((float)number);
                }
                return new AtenFloats(name, [.. numbers]);
            }
            if (type == _integer) return new AtenIntegers(name, [Int32(value)]);
            if (!Sequence(f, value)) return null;
            var values = new List<long>();
            foreach (var n in f.Items(value, 32))
            {
                if (f.Type(n) != _integer) return null;
                values.Add(Int32(n));
            }
            return new AtenIntegers(name, values.ToArray());
        }
        string expected = attr.Nullable && attr.Type.StartsWith("Optional[", StringComparison.Ordinal)
            ? attr.Type[9..^1] : attr.Type;
        return expected switch
        {
            "int" when type == _integer && name is "start" or "end" => new AtenInteger(name, Int64(value)),
            "int" or "number" or "float" when type == _integer => new AtenInteger(name, Int32(value)),
            "complex" when name == "t" && type == _complex =>
                new AtenComplex(name, PyComplex_RealAsDouble(value), PyComplex_ImagAsDouble(value)),
            "number" or "float" when type == _float => new AtenNumber(name, PyFloat_AsDouble(value)),
            "bool" or "number" when type == _boolean => new AtenFlag(name, PyObject_IsTrue(value) == 1),
            "str" when type == _str => new AtenText(name, Name(value)),
            "ScalarType" when type == _integer => new AtenType(name, TorchTypeIndex.Decode(Int64(value))),
            "ScalarType" when value == _float32 => new AtenType(name, ScalarType.Float32),
            "ScalarType" when value == _boolType => new AtenType(name, ScalarType.Bool),
            "ScalarType" when value == _int64Type => new AtenType(name, ScalarType.Int64),
            "ScalarType" when value == _int32Type => new AtenType(name, ScalarType.Int32),
            "ScalarType" when value == _bfloat16Type => new AtenType(name, ScalarType.BFloat16),
            "ScalarType" when value == _complex64Type => new AtenType(name, ScalarType.Complex64),
            "ScalarType" when value == _byteType => new AtenType(name, ScalarType.UInt8),
            "ScalarType" when value == _float64Type => new AtenType(name, ScalarType.Float64),
            _ => null
        };
    }

    private bool Sequence(Frame f, nint value) =>
        PyObject_IsTrue(f.Call(_isInstance, value, _tuple)) == 1 ||
        PyObject_IsTrue(f.Call(_isInstance, value, _list)) == 1;

    private static NotSupportedException Unsupported() => new("Unsupported ATen overload, argument or effect.");
}
