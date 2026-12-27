"""Derive a loss from the actual evaluation graph of a verified source."""

from __future__ import annotations

from dataclasses import replace
from pathlib import Path

from .contract import Limits, Training, require
from .diagnostics import parameters
from .export import capture_graph
from .onnx_graph import TYPES, shape
from .onnx_training import derive_graph
from .sources import Program
from .weights import Snapshot, Weight


def _last_projection(graph, output: str, available: set[str],
                     external: dict[str, Weight] | None = None) -> tuple[str, ...]:
    # Follow the data path. Model naming conventions such as "classifier"
    # cannot prove that a particular projection produced these predictions.
    producers = {v: n for n in graph.node for v in n.output if v}
    constants = {t.name: tuple(t.dims) for t in graph.initializer}
    if external:
        constants.update({k: w.shape for k, w in external.items()})

    def unwrap(value):
        node = producers.get(value)
        while node and node.op_type == "Identity":
            value = node.input[0]
            node = producers.get(value)
        return node, value

    node, _ = unwrap(output)
    bias = None
    if node and node.op_type == "Add":
        parts = [unwrap(k) for k in node.input]
        weights = [value for _, value in parts if value in constants]
        require(len(weights) == 1, "head_selection_required")
        bias, = weights
        node, = (op for op, value in parts if value != bias)
    require(node and node.op_type in ("Gemm", "MatMul") and len(node.input) in (2, 3),
            "head_selection_required")
    _, weight = unwrap(node.input[1])
    transpose = producers.get(weight)
    if transpose and transpose.op_type == "Transpose":
        _, weight = unwrap(transpose.input[0])
    if len(node.input) == 3 and node.input[2]:
        require(bias is None and node.op_type == "Gemm", "head_selection_required")
        _, bias = unwrap(node.input[2])
    require(weight in available and weight in constants and len(constants[weight]) == 2,
            "head_selection_required")
    if bias is None:
        return (weight,)
    require(bias in available and bias in constants and len(constants[bias]) == 1,
            "head_selection_required")
    return weight, bias


def supervised(program: Program, training: Training, manifest: dict, result: Path, limits: Limits,
               *, snapshot: Snapshot | None = None) -> None:
    objective = training.objective
    frozen = training.frozen
    transformer = program.request.source.kind == "transformers"
    require((objective or frozen) and (transformer or frozen)
            and bool(program.bindings) == bool(frozen) and not program.module.inner.training, "invalid_training")
    prediction = objective.output if objective else training.loss
    require(prediction in program.request.outputs, "head_selection_required")
    available = {p["name"] for p in manifest["parameters"]}
    selected = training.parameters
    if selected:
        parameters(program.request.source, selected, available)
    model, bindings, capture = capture_graph(program, None, manifest["inputs"], manifest["outputs"], supervised=True)
    output = next(v for v in model.graph.output if v.name == prediction)
    dims = shape(output)
    matrix = len(dims) == 2 and type(dims[1]) is int and dims[1] >= 1
    if objective:
        if objective.kind == "crossEntropy":
            require(matrix and dims[1] >= 2, "invalid_training")
        else:
            # Explicit regression targets match the whole prediction,
            # including sequence, spatial and temporal axes. Only automatic
            # head discovery requires a known final projection width.
            require(matrix or training.parameters, "head_selection_required")
    else:
        require(dims == [], "invalid_training")
    external = None
    selection = "automatic" if selected is None else "explicit"
    if frozen:
        from .frozen_state import Checkpoint
        require(snapshot is not None and output.type.tensor_type.elem_type == TYPES["float32"], "invalid_training")
        checkpoint = Checkpoint.resolve(snapshot, bindings, program.bindings, available)
        selection = frozen.selection
        if selection == "automatic":
            physical = _last_projection(model.graph, prediction, set(checkpoint.direct), checkpoint.physical)
            selected = checkpoint.logical(physical)
        elif selection == "adapter":
            selected = checkpoint.adapter(snapshot, program.adapters)
        else:
            parameters(program.request.source, selected, set(checkpoint.direct.values()))
        # The training graph keeps one port per captured weight, replacing
        # selected parameters with FP32 inputs. Add each gradient buffer,
        # lazy_reset_grad and any target introduced by the objective.
        require(selected and len(model.graph.input) + len(selected) + 1 + int(bool(objective)) <= 65536,
                "limit_exceeded")
        external = checkpoint.prepare(model.graph, frozen, selected, result, manifest)
        if external is None:
            return
    elif selected is None:
        selected = _last_projection(model.graph, prediction, available)
    require(selected and set(selected) <= available, "invalid_training")
    # Keep the encoder in evaluation mode. Only the selected variables and
    # the explicit objective participate in the ORT gradient computation.
    derived = derive_graph(model, replace(training, parameters=selected), limits, result, external=external)
    for key in ("inputs", "outputs", "graph", "externalWeights"):
        manifest[key] = derived[key]
    for parameter in manifest["parameters"]:
        parameter["requiresGrad"] = parameter["name"] in selected
    capture["method"] += "+" + derived["capture"]["method"]
    capture["objective"] = derived["capture"]["objective"]
    if objective and transformer and matrix:
        capture["head"] = {"selection": selection, "parameters": list(selected), "width": dims[1]}
    manifest["capture"] = capture
