"""Data-only test programs. Shared by boundary checks and numerical oracles."""

from __future__ import annotations


def tensor(name: str, *shape, dtype="float32") -> dict:
    return {"name": name, "shape": list(shape), "dtype": dtype}


def local(kind: str) -> dict:
    request = {
        "version": 1, "source": {"kind": "module", "path": "model.py", "weights": "state.safetensors"},
        "outputs": ["scores"],
    }
    if kind == "graph":
        request.update(
            inputs=[tensor("x", "nodes", 4), tensor("edge_index", 2, "edges", dtype="int64"),
                    tensor("edge_weight", "edges", 1), tensor("gate", "nodes", 1), tensor("skip", 4)],
            inputTree={"graph": {"dict": {"states": "x", "topology": {"tuple": ["edge_index", "edge_weight"]}}},
                       "controls": {"list": ["gate", "skip"]}},
            dimensions={"nodes": {"min": 1, "max": 64, "example": 5},
                        "edges": {"min": 1, "max": 128, "example": 8}},
        )
    elif kind == "affine":
        request.update(
            inputs=[tensor("x", "batch", "steps", 3), tensor("memory", "batch", "extent", 3)],
            positional=True, inputTree=[{"tuple": ["x", {"dict": {"history": "memory"}}]}],
            constants={"scale": 0.25},
            dimensions={"batch": {"min": 1, "max": 8, "example": 2},
                        "steps": {"min": 1, "max": 32, "example": 5},
                        "extent": {"min": 3, "max": 65, "example": 11}},
            relations={"extent": {"base": "steps", "scale": 2, "offset": 1}},
        )
    else:
        raise ValueError(kind)
    for spec in request["inputs"]:
        spec["file"] = spec["name"] + ".npy"
    return request


def decoder(kind: str, headers: list[dict], count=2) -> dict:
    if kind not in ("static", "dynamic"):
        raise ValueError(kind)
    layers = [[f"k{i}", f"v{i}"] for i in range(count)]
    dynamic = kind == "dynamic"
    request = {
        "version": 1,
        "source": {"kind": "transformers", "task": "text-generation", "path": "snapshot",
                   "revision": "3" * 40, "externalWeights": headers},
        "inputs": [tensor("ids", "batch", 1, dtype="int64"),
                   tensor("mask", "batch", "context", dtype="int64")],
        "inputTree": {"input_ids": "ids", "attention_mask": "mask",
                      "past_key_values": {"cache": {"kind": kind, "layers": layers}}},
        "constants": {"use_cache": True},
        "dimensions": {"batch": {"min": 1, "max": 4, "example": 2},
                       "context": {"min": 2 if dynamic else 1, "max": 16, "example": 4}},
        "outputs": ["logits"], "outputPaths": {},
    }
    for i, pair in enumerate(layers):
        for j, name in enumerate(pair):
            request["inputs"].append(tensor(name, "batch", 2, "past" if dynamic else 16, 4))
            output = f"present{'KV'[j]}{i}"
            request["outputs"].append(output)
            request["outputPaths"][output] = f"past_key_values.{i}.{j}"
    if dynamic:
        request["dimensions"]["past"] = {"min": 1, "max": 15, "example": 3}
        request["relations"] = {"context": {"base": "past", "scale": 1, "offset": 1}}
    return request
