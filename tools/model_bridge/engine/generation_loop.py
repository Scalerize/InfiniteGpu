"""Place one exported model step in a standard, shape-invariant ONNX Loop."""

from __future__ import annotations

import re

import numpy as np
from onnx import AttributeProto, TensorProto as T, helper, numpy_helper

from .contract import require

_INT, _BOOL = T.INT64, T.BOOL
_HIDDEN = {"decoder_input_ids", "decoder_attention_mask", "logits_to_keep"}


def _port(name, dtype, *shape):
    return helper.make_tensor_value_info(name, dtype, list(shape))


class _Ops:
    def __init__(self):
        self.body, self.outer, self.constants = [], [], []
        self.names = {}
        self.nodes = self.outer

    def constant(self, value):
        array = np.asarray(value, dtype=np.bool_ if type(value) is bool else np.int64)
        key = (array.dtype.str, array.shape, array.tobytes())
        if key in self.names:
            return self.names[key]
        name = f"iggen_c{len(self.constants)}"
        self.constants.append(numpy_helper.from_array(array, name))
        self.names[key] = name
        return name

    def __call__(self, kind: str, *args, **attrs):
        prefix = "step" if self.nodes is self.body else "init"
        name = f"iggen_{prefix}{len(self.nodes)}"
        self.nodes.append(helper.make_node(kind, list(args), [name], name=name, **attrs))
        return name


def _initial(ops, plan, primary):
    # No prompt IDs or length in the graph. The batch axis comes from the
    # actual input and all returned state retains exactly its initial shape.
    if primary is None:
        first = ops("Gather", "input_ids", ops.constant(0), axis=1)
        lengths = ops("Sub", first, first)
    else:
        lengths = ops("Expand", ops.constant(0), ops("Shape", primary, start=0, end=1))
    column = ops("Unsqueeze", lengths, ops.constant([1]))
    mask = ops("Equal", lengths, ops.constant(1))
    ids = ops("Add", column, ops.constant([[plan["padTokenId"]] * plan["maxNewTokens"]]))
    return (ids, lengths, mask), column


def _invariant_shapes(graph, ops, plan, history):
    # One shared dynamic batch may be read from any argument. In particular
    # an encoder can depend on Shape(decoder_attention_mask) despite never
    # consulting the mask's values. These ports have the exact same rank
    # and extents at every iteration. Leave all value reads untouched.
    paired = plan["kind"] == "seq2seq"
    ports = ({"decoder_input_ids", "decoder_attention_mask"} if paired
             else {"input_ids", "attention_mask", "token_type_ids"})
    queries = [n for n in graph.node if n.op_type in ("Shape", "Size")
               and len(n.input) == 1 and n.input[0] in ports]
    if not queries:
        return
    exemplar = history
    if not paired:
        steps = plan["maxNewTokens"]
        if steps == 1:
            return
        tail = ops("Gather", history, ops.constant(list(range(steps - 1))), axis=1)
        exemplar = ops("Concat", "input_ids", tail, axis=1)
    for query in queries:
        query.input[0] = exemplar


def _context(ops, names, column, plan, index, history):
    steps = plan["maxNewTokens"]
    paired = plan["kind"] == "seq2seq"
    ids = "decoder_input_ids" if paired else "input_ids"
    mask = "decoder_attention_mask" if paired else "attention_mask"
    supplied = {}
    if paired:
        supplied[ids] = ops("Add", column, ops.constant(plan["decoderStartTokenId"]))
        if mask in names:
            supplied[mask] = ops("Add", column, ops.constant(1))
    else:
        supplied.update({key: key for key in names if key not in _HIDDEN})
    if not paired:
        one = ops.constant(1)
        prompt = ops("Gather", ops("Shape", "input_ids"), one, axis=0)
    ops.nodes = ops.body
    if steps > 1:
        previous = ops.constant(list(range(steps - 1)))
        tail = ops("Gather", history, previous, axis=1)
        supplied[ids] = ops("Concat", supplied[ids], tail, axis=1)
        if mask in supplied:
            active = ops("Cast", ops("Less", previous, index), to=_INT)
            extension = ops("Add", column, active)
            supplied[mask] = ops("Concat", supplied[mask], extension, axis=1)
        if not paired and "token_type_ids" in supplied:
            last = ops("Gather", "token_type_ids", ops.constant([-1]), axis=1)
            repeated = ops("Add", last, ops.constant([0] * (steps - 1)))
            supplied["token_type_ids"] = ops("Concat", "token_type_ids", repeated, axis=1)
    # Right-hand padding is invisible to every active causal query. Select
    # its actual last valid position, never the end of the padded storage.
    position = index if paired else ops("Add", ops("Sub", prompt, one), index)
    if "logits_to_keep" in names:
        supplied["logits_to_keep"] = ops("Unsqueeze", position, ops.constant([0]))
    return supplied, position


def _subgraphs(node):
    for attr in node.attribute:
        if attr.type == AttributeProto.GRAPH:
            yield attr.g
        elif attr.type == AttributeProto.GRAPHS:
            yield from attr.graphs


def _pure(node):
    require(not node.op_type.startswith("Random") and node.op_type not in ("Bernoulli", "Multinomial"),
            "unsupported_generation")


def _rewrite(node, supplied):
    for i, key in enumerate(node.input):
        if key in supplied:
            node.input[i] = supplied[key]
    for nested in _subgraphs(node):
        for child in nested.node:
            _pure(child)
            _rewrite(child, supplied)


def _place(graph, ops, supplied, paired):
    # Hoist every pure, state-independent operation, including the encoder,
    # physical-to-logical weight conversions, and reusable attention tables.
    changing = set(supplied)
    for node in graph.node:
        _pure(node)
        dynamic = not changing.isdisjoint(node.input) or next(_subgraphs(node), None) is not None
        if dynamic:
            _rewrite(node, supplied)
            changing.update(node.output)
            ops.body.append(node)
        else:
            ops.outer.append(node)
    outer, body = [], []
    for annotation in graph.value_info:
        if annotation.name in supplied:
            continue
        if not paired:
            # Hoisted position tables and recurrent activations both refer
            # to the padded width, not the public input's sequence symbol.
            for dim in annotation.type.tensor_type.shape.dim:
                if dim.HasField("dim_param"):
                    dim.dim_param = re.sub(r"\bsequence\b", "iggen_context", dim.dim_param)
        if annotation.name in changing:
            body.append(annotation)
        else:
            outer.append(annotation)
    return outer, body


def _decode(ops, plan, index, position, projection, history, lengths, done):
    zero = ops.constant(0)
    steps = plan["maxNewTokens"]
    scores = ops("Gather", "logits", zero if projection else position, axis=1)
    token = ops("ArgMax", ops("Cast", scores, to=T.FLOAT), axis=1, keepdims=0, select_last_index=0)
    if "forcedBosTokenId" in plan:
        token = ops("Where", ops("Equal", position, zero), ops.constant(plan["forcedBosTokenId"]), token)
    if plan["forcedEosTokenIds"]:
        # Hugging Face sets all permitted final logits to zero. ArgMax chooses
        # the lowest index, including when both forced conditions coincide.
        last = ops("Equal", index, ops.constant(steps - 1))
        token = ops("Where", last, ops.constant(min(plan["forcedEosTokenIds"])), token)
    token = ops("Where", done, ops.constant(plan["padTokenId"]), token)
    column = ops("Unsqueeze", token, ops.constant([1]))
    current = ops("Equal", ops.constant(list(range(steps))), index)
    updated = ops("Where", current, column, history)
    count = ops("Add", lengths, ops("Cast", ops("Not", done), to=_INT))
    if plan["eosTokenIds"]:
        stop = ops("Equal", column, ops.constant(plan["eosTokenIds"]))
        any_stop = ops("ReduceMax", ops("Cast", stop, to=_INT), ops.constant([1]), keepdims=0)
        finished = ops("Or", done, ops("Cast", any_stop, to=_BOOL))
    else:
        finished = ops("Identity", done)
    all_done = ops("ReduceMin", ops("Cast", finished, to=_INT), keepdims=0)
    condition = ops("Equal", all_done, zero)
    return condition, updated, count, finished


def wrap(model, inputs: list[dict], outputs: list[dict], plan: dict) -> None:
    graph = model.graph
    require(len(outputs) == 1 and outputs[0]["name"] == "logits" and len(outputs[0]["shape"]) == 3
            and outputs[0]["shape"][-1] == plan["vocabSize"], "unsupported_generation")
    names = {port["name"] for port in inputs}
    reserved = {"generated_ids", "generated_length"}
    require(not any(value.name.startswith("iggen_") or value.name in reserved
                    for value in (*graph.input, *graph.initializer)), "invalid_weights")
    steps = plan["maxNewTokens"]
    ops = _Ops()
    primary = plan.get("encoderInput")
    require(primary is None or primary in names and plan["kind"] == "seq2seq", "unsupported_generation")
    initial, column = _initial(ops, plan, primary)
    _invariant_shapes(graph, ops, plan, initial[0])
    index, history, lengths, done = "iggen_index", "iggen_history", "iggen_length", "iggen_done"
    supplied, position = _context(ops, names, column, plan, index, history)
    outer_types, body_types = _place(graph, ops, supplied, plan["kind"] == "seq2seq")
    require("logits_to_keep" not in names or outputs[0]["shape"][1] == 1, "unsupported_generation")
    updated = _decode(ops, plan, index, position, "logits_to_keep" in names, history, lengths, done)

    def state(ids, count, stopped):
        return [_port(ids, _INT, "batch", steps), _port(count, _INT, "batch"), _port(stopped, _BOOL, "batch")]

    body = helper.make_graph(
        ops.body, "greedy_step",
        [_port(index, _INT), _port("iggen_condition", _BOOL), *state(history, lengths, done)],
        [_port(updated[0], _BOOL), *state(*updated[1:])], value_info=body_types,
    )
    final = ["generated_ids", "generated_length", "iggen_final_done"]
    ops.outer.append(helper.make_node(
        "Loop", [ops.constant(steps), ops.constant(True), *initial], final, name="iggen_generate", body=body,
    ))
    kept = [p for p in graph.input if p.name not in _HIDDEN]
    wrapped = helper.make_graph(ops.outer, "bounded_generation", kept, state(*final)[:2],
                                initializer=[*graph.initializer, *ops.constants], value_info=outer_types)
    graph.CopyFrom(wrapped)
    inputs[:] = [p for p in inputs if p["name"] not in _HIDDEN]
    outputs[:] = [{"name": name, "dtype": "int64", "shape": shape, "role": "output"}
                  for name, shape in zip(final[:2], (["batch", steps], ["batch"]), strict=True)]
