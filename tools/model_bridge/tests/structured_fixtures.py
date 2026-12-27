"""Small offline GNN, affine sequence and stateful decoding oracles for desktop and Python tests."""

from __future__ import annotations

import hashlib
import os
import shutil
import sys
import tempfile
from dataclasses import replace
from pathlib import Path

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["OMP_NUM_THREADS"] = "1"
os.environ["MKL_NUM_THREADS"] = "1"
HERE = Path(__file__).resolve().parents[1]
sys.path[:0] = [str(HERE), str(HERE / "tests")]

import numpy as np
import torch
from safetensors.torch import save_file

from engine.contract import BridgeError, Limits, read_request
from engine.tensors import read_inputs
from fixtures import expected, header_snapshot, save
from interop import compare, evaluate, session
from structured_signatures import decoder, local
from test_interop import capture

LOCAL = """import torch
from torch import nn

class Readout(nn.Module):
    def __init__(self):
        super().__init__()
        self.projection = nn.Linear({width}, {width})

{forward}

def build():
    return Readout()
"""

GRAPH = """    def forward(self, graph, controls):
        edges, value = graph["topology"]
        gate, skip = controls
        x = self.projection(graph["states"])
        features = x.index_select(0, edges[0]) * value
        destinations = edges[1].unsqueeze(-1).expand_as(features)
        messages = torch.zeros_like(x).scatter_add(0, destinations, features)
        return torch.tanh(x + gate * messages + skip)"""

AFFINE = """    def forward(self, record, scale):
        features, memory = record
        history = memory["history"]
        batch, steps, width = features.shape
        neighbors = history[:, 1:].reshape(batch, steps, 2, width)
        return self.projection(features + scale * neighbors.sum(2)) + history[:, :1]"""

NAMES = ("tree-graph", "tree-affine", "cache-static", "cache-dynamic")


def _digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def _case(root, index, inputs, outputs):
    destination = root if index == 0 else root / "cases" / f"{index:02d}"
    destination.mkdir(parents=True, exist_ok=True)
    for key, tensor in inputs.items():
        np.save(destination / f"{key}.npy", tensor.numpy(), allow_pickle=False)
    expected(destination, outputs)
    return {key: value.numpy() for key, value in inputs.items()}


def _local_data(kind, sizes, weights, generator):
    rows, columns = sizes
    weight, bias = weights["projection.weight"], weights["projection.bias"]

    def rand(*shape):
        return torch.randn(*shape, generator=generator)

    if kind == "affine":
        x, memory = rand(rows, columns, 3), rand(rows, 2 * columns + 1, 3)
        # Independent evaluation avoids the model's reshape and reduction.
        a = x + (memory[:, 1::2] + memory[:, 2::2]) / 4
        scores = a @ weight.T + bias + memory[:, :1]
        return {"x": x, "memory": memory}, {"scores": scores}

    x, gate, skip = rand(rows, 4), rand(rows, 1), rand(4)
    indices = torch.randint(max(1, rows - 1), (2, columns), generator=generator)
    values = rand(columns, 1)
    if columns > 1:
        indices[:, 1] = indices[:, 0]  # duplicate edge, last node remains isolated
    features = x @ weight.T + bias
    messages = torch.zeros_like(features)
    for i, (start, end) in enumerate(indices.T.tolist()):
        messages[end] += values[i] * features[start]
    scores = (features + messages * gate + skip).tanh()
    return {"x": x, "edge_index": indices, "edge_weight": values, "gate": gate, "skip": skip}, {"scores": scores}


def local_fixture(root, kind):
    graph = kind == "graph"
    width = 4 if graph else 3
    generator = torch.Generator().manual_seed(272)
    state = {"projection.weight": torch.randn(width, width, generator=generator) / width,
             "projection.bias": torch.randn(width, generator=generator) / 8}
    save_file(state, root / "state.safetensors")
    (root / "model.py").write_bytes(LOCAL.format(width=width, forward=GRAPH if graph else AFFINE).encode())
    save(root / "request.json", local(kind))
    digest = _digest(root / "model.py")
    sizes = ((5, 8), (3, 1), (7, 7), (1, 3), (64, 128)) if graph else ((2, 5), (1, 1), (5, 2), (8, 32))
    examples = [_local_data(kind, size, state, generator) for size in sizes]
    feed = [_case(root, index, values, truth) for index, (values, truth) in enumerate(examples)]
    save(root / "identity.json", {"trust": digest, "files": {p.name: _digest(p) for p in sorted(root.iterdir())
         if p.is_file() and (p.suffix in (".py", ".npy", ".safetensors") or p.name == "request.json")}})
    proof = capture(root, "out")
    assert proof["source"]["sha256"] == digest
    assert proof.get("relations") == local(kind).get("relations")
    engine, _ = session(root / "out")
    reports = []
    for (a, b), args, (_, truth) in zip(sizes, feed, examples, strict=True):
        reports.append({"size": [a, b], "errors": compare(engine, args, truth)})
    if not graph:
        request = read_request(root / "request.json", digest, True)
        with tempfile.TemporaryDirectory() as working:
            bad = Path(working) / "memory.npy"
            np.save(bad, feed[0]["memory"][:, :-1], allow_pickle=False)
            try:
                read_inputs(replace(request, inputs=(request.inputs[0], replace(request.inputs[1], file=bad))), Limits())
            except BridgeError as error:
                assert error.code == "shape_mismatch"
            else:
                raise AssertionError("an invalid concrete relation was accepted")
    return reports


def _states(cache, batch, kind):
    states = {}
    for i in range(2):
        for role in ("k", "v"):
            if cache is None:
                values = torch.empty(batch, 2, 0, 4)
            else:
                layer = cache.layers[i]
                values = layer.keys if role == "k" else layer.values
            if kind == "static":
                # Non-zero unused positions exercise the true attention mask.
                values = torch.nn.functional.pad(values, (0, 0, 0, 16 - values.shape[2]), value=.125)
            states[f"{role}{i}"] = values.contiguous()
    return states


def _prefix(model, tokens, mask, length):
    if length == 0:
        return None
    return model(input_ids=tokens[:, :length], attention_mask=mask[:, :length], use_cache=True)


def _causal_model():
    from transformers import LlamaConfig, LlamaForCausalLM

    torch.manual_seed(322)
    config = LlamaConfig(vocab_size=31, hidden_size=16, num_hidden_layers=2,
                         num_attention_heads=4, num_key_value_heads=2,
                         intermediate_size=32, max_position_embeddings=32, attention_dropout=0.0)
    config._attn_implementation = "eager"
    return LlamaForCausalLM(config).eval()


def check_decoder(root, kind, model):
    model.save_pretrained(root / "reference")
    headers = header_snapshot(root / "reference", root / "snapshot")
    save(root / "request.json", decoder(kind, headers))
    proof = capture(root, "out")
    assert proof.get("relations") == decoder(kind, []).get("relations")
    assert proof["externalWeights"]
    # Hydrate a temporary copy only. No full payload is staged for capture.
    with tempfile.TemporaryDirectory() as working:
        folder = Path(working) / "out"
        shutil.copytree(root / "out", folder)
        shutil.copyfile(root / "reference" / "model.safetensors", folder / "state-00000.safetensors")
        engine, _ = session(folder)
        try:
            return _prefixes(root, kind, model, engine)
        finally:
            del engine


def _prefixes(root, kind, model, engine):
    reports = []
    generator = torch.Generator().manual_seed(234)
    boundary = 1 if kind == "static" else 2
    with torch.no_grad():
        for batch, start in ((2, 4), (1, boundary), (3, 7), (4, 15)):
            tokens = torch.randint(1, 31, (batch, start + 1), generator=generator)
            mask = torch.ones_like(tokens)
            if start >= 4:
                mask[0, 1 if start == 7 else 0] = 0
            initial = _prefix(model, tokens, mask, start - 1)
            previous = oracle = _states(initial.past_key_values if initial is not None else None, batch, kind)
            for length in (start, start + 1):
                # Oracle recomputes the whole prefix in PyTorch. The candidate
                # consumes exactly one token and its previous ORT outputs.
                current = _prefix(model, tokens, mask, length)
                full = _states(current.past_key_values, batch, kind)
                # A fully masked leading token has no visible keys. Recomputing
                # it at another prefix length may change its hidden state. A
                # cache must preserve every historical slot byte-for-byte and
                # append only the newly calculated position.
                oracle = {key: torch.cat((oracle[key][:, :, :length - 1], value[:, :, length - 1:]), dim=2)
                          for key, value in full.items()}
                inputs = {"ids": tokens[:, length - 1:length], "mask": mask[:, :length], **previous}
                outputs = {"logits": current.logits[:, -1:]}
                mapping = {key: f"present{key.upper()}" for key in oracle}
                outputs.update({mapping[key]: value for key, value in oracle.items()})
                feed = _case(root, len(reports), inputs, outputs)
                results, errors = evaluate(engine, feed, outputs, atol=1e-6, rtol=2e-5)
                for key, output in mapping.items():
                    assert results[output][:, :, :length - 1].tobytes() == feed[key][:, :, :length - 1].tobytes()
                    assert results[output][:, :, length:].tobytes() == feed[key][:, :, length:].tobytes()
                previous = {key: torch.from_numpy(results[output]) for key, output in mapping.items()}
                reports.append({"size": [batch, length], "errors": errors})
    return reports


def generate(root: Path, name: str):
    if name not in NAMES:
        raise ValueError(name)
    destination = root / name
    destination.mkdir()
    scheme, kind = name.split("-")
    reports = (local_fixture(destination, kind) if scheme == "tree"
               else check_decoder(destination, kind, _causal_model()))
    save(destination / "parity.json", {"cases": reports})
    return reports


if __name__ == "__main__":
    target = Path(sys.argv[1]).resolve(strict=True)
    for selected in sys.argv[2:] or NAMES:
        result = generate(target, selected)
        print(selected, len(result), max(max(row["errors"].values()) for row in result))
