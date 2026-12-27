"""Keep immutable library weights out of the optimizer's checkpoint and memory.

Only the portable model contains external data. For a terminal update the ORT
session is initialized to open the mutable checkpoint. The full backward pass
has already been computed by the model partitions. No call to TrainStep may
be made against this graph without supplying all of its private weight ports.
"""

from __future__ import annotations

from collections.abc import Sequence

from onnx import AttributeProto as Attr, TensorProto as T, helper

from .contract import require
from .onnx_graph import TYPES
from .onnx_lowering import values

PREFIX = "ig_frozen_"


def private_inputs(graph, frozen: Sequence[str], before: str) -> list[dict]:
    """Substitute typed inputs for the verified, immutable initializers only."""
    initializers = {tensor.name: tensor for tensor in graph.initializer}
    public = list(graph.input)
    require(frozen and len(frozen) == len(set(frozen)) and set(frozen) <= initializers.keys()
            and len(initializers) == len(graph.initializer)
            and len(frozen) + len(public) <= 65536, "invalid_training")
    require(not any(name.startswith(PREFIX) for name in values(graph)), "invalid_training")
    require(not any(a.type in (Attr.GRAPH, Attr.GRAPHS) for n in graph.node for a in n.attribute),
            "unsupported_graph")
    private, bindings, aliases = [], [], {}
    for i, key in enumerate(frozen):
        weight = initializers[key]
        name = f"{PREFIX}{i:05d}"
        private.append(helper.make_tensor_value_info(name, weight.data_type, list(weight.dims)))
        bindings.append({"name": name, "weight": key})
        aliases[key] = name
    require(all(p.name not in aliases for p in (*graph.input, *graph.output)), "invalid_training")
    index = next((i for i, p in enumerate(public) if p.name == before), None)
    require(index is not None, "invalid_training")
    used = set()
    for node in graph.node:
        for i, key in enumerate(node.input):
            if key in aliases:
                used.add(key)
                node.input[i] = aliases[key]
    require(used == aliases.keys(), "invalid_training")
    retained = [value for value in graph.value_info if value.name not in aliases]
    del graph.value_info[:]
    graph.value_info.extend(retained)
    del graph.input[:]
    graph.input.extend(public[:index] + private + public[index:])
    del graph.initializer[:]
    graph.initializer.extend(value for key, value in initializers.items() if key not in aliases)
    return bindings


def detach(model, manifest: dict, frozen: dict, before: str) -> None:
    """Verify every exported span before making the terminal graph autonomous."""
    weights = {v.name: v for v in model.graph.initializer if v.data_location == T.EXTERNAL}
    external = manifest["externalWeights"]
    require(len(external) == len(weights), "invalid_training")
    for item in external:
        tensor = weights.get(item["name"])
        require(tensor is not None and TYPES[item["dtype"]] == tensor.data_type
                and list(tensor.dims) == item["shape"] and not tensor.HasField("raw_data")
                and len(tensor.external_data) == 3
                and {v.key: v.value for v in tensor.external_data} == {
                    "location": item["file"], "offset": str(item["offset"]), "length": str(item["bytes"]),
                }, "invalid_training")
    frozen["ports"] = private_inputs(model.graph, [v["name"] for v in external], before)
    require(not model.metadata_props, "invalid_training")
    for key, value in (("sourceSha256", manifest["source"]["sha256"]),
                       ("revision", manifest["source"]["revision"]),
                       ("trainableSha256", frozen["trainableSha256"])):
        model.metadata_props.add(key=f"infinitegpu.training.{key}", value=value)
