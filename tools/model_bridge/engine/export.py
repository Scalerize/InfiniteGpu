"""Capture the complete program and lower it to a portable ONNX graph."""

from __future__ import annotations

from pathlib import Path

import onnx
import torch
from onnx import TensorProto, inliner

from . import branch_guards, cache_contract, decomposition, export_guards, singleton
from .contract import BridgeError, Limits, require
from .derivatives import Differentiation, LiftedGradients
from .diagnostics import installed, stage
from .graphs import describe
from .onnx_graph import TYPES, normalize, write_graph
from .unread_state import prove_unread
from .sources import Program
from .tensors import dtype_name
from .weight_conversions import Binding, insert_conversions
from .weights import Weight

OPSET = 18
# The desktop ONNX envelope checks this bound before compiling a partition.
MAX_PIPELINE_NODES = 65_536


def _compact(model: onnx.ModelProto, maximum: int = MAX_PIPELINE_NODES) -> onnx.ModelProto:
    """Reduce an oversized unrolled graph while the external weights are inputs."""
    if len(model.graph.node) <= maximum:
        return model
    from onnxscript import optimizer

    def ports(graph):
        return [(p.name, p.type.SerializeToString(deterministic=True)) for p in (*graph.input, *graph.output)]

    before = ports(model.graph)
    candidate = optimizer.optimize(model, num_iterations=1, onnx_shape_inference=False,
                                   input_size_limit=16_384, output_size_limit=16_384)
    require(len(candidate.graph.node) <= maximum, "limit_exceeded")
    require(candidate.ir_version == model.ir_version and candidate.opset_import == model.opset_import
            and not candidate.functions and not candidate.training_info and ports(candidate.graph) == before,
            "unsupported_graph")
    return candidate


def _axes(program: Program):
    request = program.request
    # Dim arithmetic passes the base name through SymPy. Never send a caller's
    # name to its parser (even ordinary identifiers such as N or E have meaning).
    # normalize() recovers the public names from the typed input ports.
    bases = {rule.base for rule in request.relations.values()}
    aliases = {key: f"_ig_axis_{index}" for index, key in enumerate(sorted(bases))}
    symbols = {key: torch.export.Dim(aliases.get(key, key), min=dim.minimum, max=dim.maximum)
               for key, dim in request.dimensions.items() if key not in request.relations}
    for key, rule in request.relations.items():
        symbols[key] = rule.apply(symbols[rule.base])
    return tuple({axis: symbols[n] for axis, n in enumerate(spec.shape) if isinstance(n, str)}
                 for spec in request.inputs)


def _stateless(captured) -> None:
    # Pre-dispatch export may still contain mutable ATen operations. Let
    # functionalization distinguish writes to temporary tensors from writes
    # to caller inputs or persistent module state.
    signature = captured.graph_signature
    if any(getattr(getattr(node.target, "_schema", None), "is_mutable", False)
           for node in captured.graph_module.graph.nodes):
        signature = captured.run_decompositions({}).graph_signature
    require(not signature.buffers_to_mutate and not signature.user_inputs_to_mutate, "unsupported_state")


def _capture(program: Program, training: Differentiation | None):
    axes = _axes(program)
    dynamic = bool(program.request.dimensions)
    module = program.module
    args = program.arguments
    # Ports.forward takes *values, so the tuple of input shapes is one
    # parameter of the Python signature. The later FX graph has ordinary args.
    shapes = (axes,) if dynamic else None
    with torch.set_grad_enabled(training is not None):
        if program.pipeline is not None:
            require(not dynamic and not training and program.bindings, "invalid_signature")
            captured = torch.export.export(module, args, strict=False)
            _stateless(captured)
            return captured, "make_fx+torch.export", export_guards.verify(captured, program.request, [], [])
        method = "torch.export"
        try:
            with branch_guards.observe(dynamic, strict=True) as predicates:
                captured = torch.export.export(module, args, dynamic_shapes=shapes, strict=True)
        except torch._dynamo.exc.Unsupported:
            # Some installed forward methods check package availability via
            # importlib. Run those Python checks under export's fake-tensor
            # tracer. Never specialize a supplied Python program this way.
            if program.request.source.kind not in ("transformers", "diffusers"):
                raise
            with branch_guards.observe(dynamic, strict=False) as predicates:
                captured = torch.export.export(module, args, dynamic_shapes=shapes, strict=False)
            method += ".non_strict"
        _stateless(captured)
        ports = [spec.value() for spec in program.request.inputs]
        check = export_guards.verify(captured, program.request, ports, predicates)
        if training:
            require(check.singleton is None, "unsupported_guard")
            shapes = tuple({} for _ in training.parameters) + axes if dynamic else None
            try:
                graph = LiftedGradients(captured, training)
                values = tuple(t for _, t in training.parameters) + args
                captured = torch.export.export(graph, values, dynamic_shapes=(shapes,) if dynamic else None,
                                               strict=True)
                method += "+aot_autograd"
            except (RuntimeError, ValueError, KeyError, NotImplementedError, AssertionError, BridgeError) as error:
                if isinstance(error, BridgeError) and error.code == "unsupported_state":
                    raise
                graph, values = training.joint(captured.module(), args, dynamic)
                captured = torch.export.export(graph, values, dynamic_shapes=shapes, strict=True)
                method += "+torch.func"
            _stateless(captured)
            joint = export_guards.verify(captured, program.request, training.parameter_inputs() + ports, [])
            require(joint.singleton is None, "unsupported_guard")
            check = export_guards.Check(check.assertions + joint.assertions, edits=joint.edits)
    return captured, method, check


def _explicit_defaults(module: torch.fx.GraphModule) -> None:
    """Resolve default-value discrepancies between pinned ATen and ONNXScript."""
    changed = False
    for node in module.graph.nodes:
        # AOT writes the full_like default explicitly for the scalar loss
        # seed. The pinned ONNX translator omits this optional keyword.
        if (node.target == torch.ops.aten.full_like.default
                and node.kwargs.get("memory_format") is torch.preserve_format):
            node.kwargs = {k: v for k, v in node.kwargs.items() if k != "memory_format"}
            changed = True
        # The default step in ONNXScript can be 1.0 instead of the integer
        # one inferred by ATen. Preserve the actual captured integer type.
        if (node.target in (torch.ops.aten.arange.default, torch.ops.aten.arange.start,
                           torch.ops.aten.arange.start_step)
                and node.kwargs.get("dtype") is None
                and getattr(node.meta.get("val"), "dtype", None) == torch.int64):
            node.kwargs = {**node.kwargs, "dtype": torch.int64}
            changed = True
    if changed:
        module.recompile()


def _serialize(captured, bindings: dict[str, Binding], pending=frozenset()) -> tuple[onnx.ModelProto, dict[str, Binding]]:
    _explicit_defaults(captured.graph_module)
    exported = torch.onnx.export(
        captured, f=None, dynamo=True, fallback=False, verbose=False, optimize=False,
        opset_version=OPSET, external_data=False,
    )
    external = {}
    if bindings:
        # Keep fake tensors out of protobuf serialization. Validate the graph
        # while they are ordinary ports, then restore exact byte references.
        graph = exported.model.graph
        for key, tensor in list(graph.initializers.items()):
            name = key.removeprefix("inner.")
            require(name not in pending, "invalid_weights")
            weight = bindings.get(name)
            if weight is None:
                continue
            require(tuple(tensor.shape) == weight.shape and int(tensor.dtype) == TYPES[weight.dtype],
                    "invalid_weights")
            del graph.initializers[key]
            tensor.const_value = None
            graph.inputs.append(tensor)
            external[key] = weight
        require(external, "invalid_weights")
    model = inliner.inline_local_functions(exported.model_proto)
    require(4 <= model.ir_version <= 11 and not model.functions and not model.training_info, "unsupported_graph")
    require(any(op.domain == "" and op.version == OPSET for op in model.opset_import), "unsupported_graph")
    # Local inlining can leave unused torch library imports. All nodes are
    # checked recursively before the model is emitted.
    del model.opset_import[:]
    model.opset_import.add(domain="", version=OPSET)
    return model, external


def _defaults(graph, training: Differentiation | None) -> None:
    if training is None:
        return
    for port, (_, tensor) in zip(training.parameter_inputs(), training.parameters, strict=True):
        values = tensor.detach().cpu().contiguous().reshape(-1).view(torch.uint8)
        graph.initializer.append(TensorProto(name=port["name"], data_type=TYPES[dtype_name(tensor)],
                                             dims=list(tensor.shape), raw_data=values.numpy().tobytes()))


def _translate(captured, program: Program, inputs, outputs, training, *, retry=False):
    from torch.onnx._internal.exporter._errors import ConversionError

    proof, assertions = None, 0
    try:
        model, ports = _serialize(captured, program.bindings, program.pending)
    except ConversionError as failure:
        alternative = decomposition.retry(captured, failure, program.request, inputs) if retry else None
        if alternative is None:
            raise
        lowered, proof, assertions = alternative
        model, ports = _serialize(lowered, program.bindings, program.pending)
    bindings, conversions = insert_conversions(model, ports, lambda prefix: _serialize(prefix, {})[0])
    if program.pipeline is not None:
        model = _compact(model)
    if program.adapters and program.bindings:
        emitted = {w.name for w in bindings.values()}
        for adapter in program.adapters:
            require(all(t["a"] in emitted and t["b"] in emitted for t in adapter["targets"]),
                    "invalid_adapter")
    state_names = {"inner." + key: key for key in program.module.inner.state_dict()} if not training else None
    normalize(model, inputs, outputs, bindings, state_names)
    return model, bindings, conversions, proof, assertions


def _singleton(program, symbol, method, model, bindings, conversions, inputs, outputs):
    singleton.check_cost(model)
    other, detail = singleton.specialize(program, symbol)
    captured, other_method, check = _capture(other, None)
    prove_unread(captured, other.pending, False)
    count = len(captured.graph.nodes)
    require(method == other_method and check.singleton is None, "unsupported_guard")
    require(0 < count <= singleton.MAX_BRANCH_NODES, "limit_exceeded")
    other_inputs = [spec.value() for spec in other.request.inputs]
    other_outputs = [dict(port) for port in outputs]
    check.apply()
    alternate, other_bindings, other_conversions, _, _ = _translate(captured, other, other_inputs, other_outputs, None)
    require(other_conversions == conversions, "unsupported_guard")
    singleton.join(model, alternate, detail, bindings, other_bindings, inputs, other_inputs, outputs, other_outputs)
    return {**detail, "nodes": count}, check.assertions


def capture_graph(program: Program, training: Differentiation | None, inputs: list[dict],
                  outputs: list[dict], *, supervised: bool = False) -> tuple[onnx.ModelProto, dict[str, Weight], dict]:
    source = program.request.source
    with stage(source, "capture", fallback="dynamic_required"):
        try:
            captured, method, check = _capture(program, training)
        except torch._dynamo.exc.UserError as error:
            if installed(source) and error.error_type in (torch._dynamo.exc.UserErrorType.CONSTRAINT_VIOLATION,
                                                         torch._dynamo.exc.UserErrorType.DYNAMIC_DIM):
                raise BridgeError("shape_mismatch") from error
            raise
        omission = prove_unread(captured, program.pending, supervised or training is not None)
        fx_nodes = describe(captured.graph_module)
        assertions, profile = check.assertions, None
    with stage(source, "translation", fallback="unsupported_graph" if installed(source) else "dynamic_required"):
        check.apply()
        model, bindings, conversions, lowering, checked = _translate(
            captured, program, inputs, outputs, training,
            retry=check.singleton is None and program.pipeline is None)
        assertions += checked
        if check.singleton:
            require(not (training or supervised) and len(fx_nodes) <= singleton.MAX_BRANCH_NODES, "unsupported_guard")
            try:
                profile, count = _singleton(program, check.singleton, method, model, bindings, conversions,
                                            inputs, outputs)
                assertions += count
            except (RuntimeError, ValueError, NotImplementedError, AssertionError) as error:
                raise BridgeError("unsupported_guard") from error
        if cache_contract.specification(program.request.input_tree):
            cache_contract.validate_outputs(program.request, outputs)
        forecast = None
        if program.request.forecast:
            from .time_series import evidence
            require(not (supervised or training), "invalid_training")
            forecast = evidence(program.request.forecast, outputs, program.request.inputs[0].dtype)
        if program.checkpoint_conversion:
            from .checkpoint_profiles import verify_export
            verify_export(program.checkpoint_conversion, bindings, conversions)
        generation = program.processor.generation if program.processor else None
        if generation:
            from .generation_loop import wrap
            wrap(model, inputs, outputs, generation)
        if program.pipeline is not None:
            p = program.pipeline["profile"]
            temporal = [p["num_frames"]] if "num_frames" in p else []
            require(len(outputs) == 1 and outputs[0]["dtype"] == "float32"
                    and outputs[0]["shape"] == [1, *temporal, 3, p["height"], p["width"]],
                    "shape_mismatch")
        _defaults(model.graph, training)
    return model, bindings, {
        "method": method,
        "nodes": fx_nodes,
        **export_guards.evidence(program.request, inputs, assertions, profile),
        **({"omittedState": omission} if omission else {}),
        **({"decomposition": lowering} if lowering else {}),
        **({"generation": generation} if generation else {}),
        **({"timeSeries": forecast} if forecast else {}),
        **({"weightConversions": conversions} if conversions else {}),
        "constraints": [{"symbol": str(k), "range": str(v)} for k, v in captured.range_constraints.items()],
    }


def write_onnx(program: Program, training: Differentiation | None, inputs: list[dict], outputs: list[dict],
               result: Path, limits: Limits) -> dict:
    model, bindings, capture = capture_graph(program, training, inputs, outputs)
    return {**write_graph(model, result, limits, bindings), "capture": capture}
