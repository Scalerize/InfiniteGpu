"""Bind PEFT LoRA layers to a caller-supplied local base, without fetching code."""

from __future__ import annotations

import math
import re
from dataclasses import dataclass

import torch
from torch import nn

from .contract import COMMIT, BridgeError, Source, require, unique
from .lora_layout import Pair, ProjectedLinear, Rows, key as _key, positive as _positive, raw_pairs
from .weights import AdapterState, Snapshot, Weight

# Only the explicit numeric fields below reach PEFT. In particular neither
# auto_mapping nor base_model_name_or_path is an import or download instruction.
_METADATA = frozenset({
    "base_model_name_or_path", "auto_mapping", "inference_mode", "init_lora_weights",
    "megatron_core", "peft_version", "qalora_group_size", "revision", "task_type",
})
_CONFIG = frozenset({
    "alpha_pattern", "bias", "exclude_modules", "fan_in_fan_out", "lora_alpha", "lora_dropout",
    "peft_type", "r", "rank_pattern", "target_modules", "use_rslora",
})
_FACTOR = re.compile(r"([a-zA-Z0-9_.-]+)\.lora_([AB])(?:\.default)?\.weight\Z")


@dataclass(frozen=True)
class Target:
    module: str
    a: Weight
    b: Weight
    rank: int
    alpha: float
    factor: float
    rows: Rows | None = None

    def value(self) -> dict:
        data = {"module": self.module, "a": self.a.name, "b": self.b.name,
                "rank": self.rank, "alpha": self.alpha, "factor": self.factor}
        if self.rows:
            data["rows"] = self.rows.value()
        return data


def _config(state: AdapterState, source: Source) -> None:
    data = state.config
    require(data.get("peft_type") == "LORA" and data.get("bias", "none") == "none", "unsupported_adapter")
    for key, v in data.items():
        if key not in _CONFIG and key not in _METADATA:
            require(v is None or v is False or v == [] or v == {}, "unsupported_adapter")
    for key in ("fan_in_fan_out", "use_rslora"):
        require(type(data.get(key, False)) is bool, "invalid_adapter")
    dropout = data.get("lora_dropout", 0)
    require(type(dropout) in (float, int) and 0 <= dropout <= 1, "invalid_adapter")
    _positive(data.get("r"), integer=True)
    _positive(data.get("lora_alpha"))
    revision = data.get("revision")
    if type(revision) is str and COMMIT.fullmatch(revision):
        require(source.revision == revision, "invalid_adapter")


def _matches(names: list[str], available: set[str]) -> dict[str, set[str]]:
    # PEFT also accepts arbitrary regular expressions. Never execute one
    # supplied by a repository. Literal suffix lists cover normal checkpoints.
    require(type(names) is list and 0 < len(names) <= 8192, "unsupported_adapter")
    unique([_key(item) for item in names], "invalid_adapter")
    result = {name: set() for name in names}
    for path in available:
        suffix = path
        while suffix:
            if suffix in result:
                result[suffix].add(path)
            suffix = suffix.partition(".")[2]
    require(all(result.values()), "invalid_adapter")
    return result


def _paths(names, available: set[str]) -> set[str]:
    return set().union(*_matches(names, available).values())


def _overrides(data: dict, targets: set[str], key: str) -> dict:
    entries = data.get(key, {})
    require(type(entries) is dict and len(entries) <= 8192, "invalid_adapter")
    result = {}
    if not entries:
        return result
    for pattern, matches in _matches(list(entries), targets).items():
        value = entries[pattern]
        _positive(value, integer=key == "rank_pattern")
        require(matches.isdisjoint(result), "invalid_adapter")
        result.update(dict.fromkeys(matches, value))
    return result


def _dimensions(layer: nn.Module, rank: int, transpose: bool) -> tuple[tuple, tuple]:
    from transformers.pytorch_utils import Conv1D

    if isinstance(layer, nn.Linear) and not transpose:
        return (rank, layer.in_features), (layer.out_features, rank)
    if isinstance(layer, Conv1D) and transpose:
        inputs, outputs = layer.weight.shape
        return (rank, inputs), (outputs, rank)
    if isinstance(layer, (nn.Conv1d, nn.Conv2d, nn.Conv3d)) and not transpose and layer.groups == 1:
        return (rank, layer.in_channels, *layer.kernel_size), (layer.out_channels, rank, *(1 for _ in layer.kernel_size))
    raise BridgeError("unsupported_adapter")


def _peft_pairs(state: AdapterState, source: Source, modules: dict[str, nn.Module]) -> list[Pair]:
    _config(state, source)
    data = state.config
    names = _paths(data.get("target_modules"), set(modules))
    if data.get("exclude_modules") not in (None, []):
        names -= _paths(data["exclude_modules"], set(modules))
    require(names, "invalid_adapter")
    ranks = _overrides(data, names, "rank_pattern")
    alphas = _overrides(data, names, "alpha_pattern")
    prefixes = ("", "base_model.model.", "base_model.")
    if source.component:
        prefixes += tuple(prefix + source.component + "." for prefix in prefixes)
    pairs = {}
    for key, weight in state.weights.items():
        match = _FACTOR.fullmatch(key)
        require(match, "invalid_adapter")
        path, factor = match.groups()
        candidates = {path[len(prefix):] for prefix in prefixes if path.startswith(prefix)} & names
        require(len(candidates) == 1, "invalid_adapter")
        pair = pairs.setdefault(candidates.pop(), {})
        require(factor not in pair, "invalid_adapter")
        pair[factor] = weight
    require(pairs.keys() == names, "invalid_adapter")
    result = []
    for path in sorted(names):
        pair = pairs[path]
        require(pair.keys() == {"A", "B"}, "invalid_adapter")
        a, b = pair["A"], pair["B"]
        rank = ranks.get(path, data["r"])
        alpha = alphas.get(path, data["lora_alpha"])
        result.append(Pair(path, a, b, rank, alpha))
    return result


def _targets(state: AdapterState, source: Source, modules: dict[str, nn.Module]) -> list[Target]:
    data = state.config
    pairs = raw_pairs(state, modules) if data.get("format") == "lora" else _peft_pairs(state, source, modules)
    result = []
    for pair in pairs:
        path, a, b, rank, alpha = pair.module, pair.a, pair.b, pair.rank, pair.alpha
        effective = state.source.scale * alpha / (math.sqrt(rank) if data.get("use_rslora") else rank)
        require(abs(effective) <= 3.4e38, "invalid_adapter")
        expected = _dimensions(modules[path], rank, data.get("fan_in_fan_out", False))
        shape = (pair.rows.count, b.shape[1]) if pair.rows else b.shape
        require((a.shape, shape) == expected and a.dtype == b.dtype
                and a.dtype in ("float32", "float16", "bfloat16", "float64"), "invalid_adapter")
        result.append(Target(path, a, b, rank, alpha, effective, pair.rows))
    return result


def _inject(model: nn.Module, state: AdapterState, targets: list[Target], slot: str) -> dict[str, Weight]:
    from peft import LoraConfig, inject_adapter_in_model
    from peft.tuners.lora.layer import LoraLayer

    config = state.config
    rank = config.get("r", targets[0].rank)
    alpha = config.get("lora_alpha", targets[0].alpha)
    # Use only resolved module names and literal rank/alpha choices. Avoid
    # forwarding arbitrary fields, regexes, remote classes or initializers.
    selected = LoraConfig(
        r=rank, lora_alpha=alpha, init_lora_weights=False, inference_mode=True,
        target_modules=[v.module for v in targets], fan_in_fan_out=config.get("fan_in_fan_out", False),
        rank_pattern={re.escape(v.module): v.rank for v in targets if v.rank != rank},
        alpha_pattern={re.escape(v.module): v.alpha for v in targets if v.alpha != alpha},
        use_rslora=config.get("use_rslora", False), bias="none", lora_dropout=0.,
    )
    inject_adapter_in_model(selected, model, adapter_name=slot, low_cpu_mem_usage=bool(state.source.external))
    actual = {k for k, v in model.named_modules() if isinstance(v, LoraLayer) and slot in v.scaling}
    require(actual == {t.module for t in targets}, "invalid_adapter")
    weights = {}
    shared = {}
    for target in targets:
        layer = model.get_submodule(target.module)
        layer.set_scale(slot, state.source.scale)
        require(layer.r[slot] == target.rank and math.isclose(layer.scaling[slot], target.factor, rel_tol=1e-12),
                "invalid_adapter")
        full = "lora_B." + slot
        if target.rows:
            # B is stored exactly once, at its original shape. Slices and
            # permutations become ordinary ONNX operations on that matrix.
            if target.a.name in shared:
                previous, matrix = shared[target.a.name]
                layer.lora_A[slot] = previous
                layer.lora_B[slot] = ProjectedLinear(matrix, target.rows)
                continue
            matrix = nn.Linear(target.rank, target.b.shape[0], bias=False, device="meta")
            shared[target.a.name] = (layer.lora_A[slot], matrix)
            layer.lora_B[slot] = ProjectedLinear(matrix, target.rows)
            full += ".source"
        for suffix, value in (("lora_A." + slot, target.a), (full, target.b)):
            logical = f"{target.module}.{suffix}.weight"
            require(tuple(model.get_parameter(logical).shape) == value.shape, "invalid_adapter")
            weights[logical] = value
    return weights


def _load_payload(model: nn.Module, state: AdapterState, bindings: dict[str, Weight]) -> None:
    from safetensors.torch import load_file

    for file in sorted({v.file for v in bindings.values()}):
        tensors = load_file(state.source.path / file, device="cpu")
        required = {key: v for key, v in bindings.items() if v.file == file}
        # Scalar .alpha tensors have already been checked byte-for-byte by raw_pairs.
        require(tensors.keys() == {w.name for w in state.weights.values() if w.file == file}, "invalid_adapter")
        for key, item in required.items():
            value = tensors[item.name]
            require(tuple(value.shape) == item.shape and value.dtype == getattr(torch, item.dtype), "invalid_adapter")
            parent, _, name = key.rpartition(".")
            setattr(model.get_submodule(parent), name, nn.Parameter(value, requires_grad=False))


def adapt(model: nn.Module, source: Source, snapshot: Snapshot) -> tuple[dict[str, Weight], list[dict]]:
    require(isinstance(model, nn.Module), "unsupported_adapter")
    modules = dict(model.named_modules())
    plans = [_targets(state, source, modules) for state in snapshot.adapters]
    targeted = [t.module for targets in plans for t in targets]
    unique(targeted, "invalid_adapter")
    paths = set(targeted)
    external = {}
    for key, item in snapshot.external.items():
        parent, _, leaf = key.rpartition(".")
        external[f"{parent}.base_layer.{leaf}" if parent in paths else key] = item
    metadata = []
    for index, (state, targets) in enumerate(zip(snapshot.adapters, plans, strict=True)):
        try:
            bindings = _inject(model, state, targets, f"ig{index}")
            if state.source.external:
                require(external.keys().isdisjoint(bindings), "invalid_adapter")
                external.update(bindings)
            else:
                _load_payload(model, state, bindings)
        except (BridgeError, MemoryError, PermissionError, ImportError):
            raise
        except Exception as error:
            raise BridgeError("invalid_adapter") from error
        metadata.append({"sha256": state.fingerprint, "revision": state.source.revision, "scale": state.source.scale,
                         "rankStabilized": state.config.get("use_rslora", False),
                         "targets": [v.value() for v in targets]})
    # PEFT can change the active adapter while another slot is injected.
    # Restore the selected disjoint slot on every layer after all injections.
    for index, targets in enumerate(plans):
        for target in targets:
            model.get_submodule(target.module).set_adapter([f"ig{index}"])
    model.eval().requires_grad_(False)
    return external, metadata
