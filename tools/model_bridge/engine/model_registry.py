"""Choose an installed Transformers class from declarations and complete checkpoint evidence."""

from __future__ import annotations

import copy
from dataclasses import dataclass

import torch

from .contract import BridgeError, Source, TaskSelectionRequired, name, require
from .parameter_binding import empty, matches
from .weights import inventory

MAX_CANDIDATES = 16
MAX_COMPARISONS = 1 << 20


@dataclass(frozen=True)
class Selection:
    entry: str
    tested: int = 0

    @property
    def evidence(self):
        if not self.tested:
            return None
        return {"version": 1, "method": "registry-weights", "tested": self.tested, "matched": 1}


def _classes(factory, config):
    mapping = getattr(factory, "_model_mapping", {})
    if mapping is None or type(config) not in mapping:
        return ()
    try:
        cls = mapping[type(config)]
    except (AttributeError, ImportError, KeyError, ValueError):
        # A lazy factory can be unavailable in the pinned CPU installation.
        return ()
    return tuple(c for c in (cls if isinstance(cls, (tuple, list)) else (cls,)) if isinstance(c, type))


def for_task(task: str, config, requested: str | None) -> str:
    from transformers.pipelines import check_task

    # check_task only looks up the installed registry. Never pass a model
    # name to pipeline(), which can implicitly fetch the task's default model.
    try:
        _, definition, _ = check_task(task)
    except (KeyError, ValueError) as error:
        raise BridgeError("unsupported_model") from error
    for factory in definition.get("pt", ()):
        classes = _classes(factory, config)
        if classes:
            if not requested or requested == factory.__name__:
                return factory.__name__
            if any(cls.__name__ == requested for cls in classes):
                return requested
    raise BridgeError("unsupported_model")


def _installed(key):
    import transformers
    from transformers import PreTrainedModel

    try:
        cls = getattr(transformers, name(key), None)
    except (AttributeError, ImportError):
        return None
    if isinstance(cls, type) and cls.__module__.startswith("transformers.models.") and issubclass(cls, PreTrainedModel):
        return cls
    return None


def _registry(config):
    from transformers.models.auto import modeling_auto
    from transformers.models.auto.auto_factory import _BaseAutoModelClass

    found = {}
    # Lookup by config class in each lazy registry. Calling .keys() on a
    # mapping would instead import all supported architectures.
    for key, factory in vars(modeling_auto).items():
        if (not key.startswith("AutoModel") or not isinstance(factory, type)
                or not issubclass(factory, _BaseAutoModelClass)):
            continue
        for cls in _classes(factory, config):
            if _installed(cls.__name__) is cls:
                found[cls.__name__] = cls
                require(len(found) <= MAX_CANDIDATES, "limit_exceeded")
    return found


def _choices(config, candidates):
    from transformers.pipelines import PIPELINE_REGISTRY

    tasks = {key: set() for key in candidates}
    for task, definition in PIPELINE_REGISTRY.supported_tasks.items():
        for factory in definition.get("pt", ()):
            for cls in _classes(factory, config):
                if cls.__name__ in tasks:
                    tasks[cls.__name__].add(task)
    choices = [{"task": task, "className": key} for key in sorted(tasks)
               for task in sorted(tasks[key] or {"auto"})]
    require(len(choices) <= 32, "limit_exceeded")
    return choices


def selected_base(model, weights):
    """Select a complete registered backbone by its declared storage namespace.

    Only used for a user-selected feature extractor, or to offer that explicit
    choice. Keep document keys and byte ranges on each Weight. A missing part
    of the encoder must never be supplied by an unrelated prediction head.
    """
    from transformers import AutoModel

    prefix = getattr(model, "base_model_prefix", "")
    if (not prefix or type(model) not in _classes(AutoModel, model.config)
            or model.base_model is not model):
        return None
    scope = prefix + "."
    if not any(key.startswith(scope) for key in weights):
        return None
    state = model.state_dict()
    modules = {key.partition(".")[0] for key in state}
    buffers = dict(model.named_buffers())
    selected = {}
    for key, weight in weights.items():
        require(not any(part.lower().startswith("lora_") for part in key.split(".")), "invalid_weights")
        if not key.startswith(scope):
            # Reject mixed prefixed and unprefixed forms, even when shapes agree.
            require(key.partition(".")[0] not in modules and "." in key, "invalid_weights")
            continue
        name = key[len(scope):]
        if name not in state and name in buffers and name.rpartition(".")[2] == "position_ids":
            # Older Transformers versions saved this non-persistent position buffer.
            buffer = buffers[name]
            require(weight.shape == tuple(buffer.shape) and getattr(torch, weight.dtype) == buffer.dtype,
                    "invalid_weights")
            continue
        require(name and name not in selected, "invalid_weights")
        selected[name] = weight
    require(selected, "invalid_weights")
    return selected


def _compatible(cls, config, weights, *, base=False) -> bool:
    # Each candidate gets fresh configuration and state, even for models with
    # shared embeddings. No captured tensor, RNG state or config is reused.
    try:
        with empty(True):
            model = cls(copy.deepcopy(config))
        model.tie_weights()
        if base:
            weights = selected_base(model, weights)
            if weights is None:
                return False
        matches(model, weights)
        return True
    except BridgeError as error:
        if error.code not in ("invalid_weights", "unsupported_model", "unsupported_graph"):
            raise
    except (TypeError, ValueError, AttributeError, NotImplementedError, KeyError):
        pass
    return False


def automatic(source: Source, config, architectures, weights=None) -> Selection:
    require(type(architectures) in (tuple, list), "invalid_source")
    require(len(architectures) <= MAX_CANDIDATES, "limit_exceeded")
    if not architectures and (source.config_only or source.kind != "transformers"):
        return Selection("AutoModel")
    candidates = {}
    for value in architectures:
        cls = _installed(value)
        if cls is not None:
            candidates[cls.__name__] = cls
    if len(architectures) == 1:
        if candidates:
            return Selection(next(iter(candidates)))
        # Preserve a declaration naming an official factory itself.
        from transformers.models.auto import modeling_auto
        from transformers.models.auto.auto_factory import _BaseAutoModelClass
        key = architectures[0]
        cls = vars(modeling_auto).get(key)
        if isinstance(cls, type) and issubclass(cls, _BaseAutoModelClass) and _classes(cls, config):
            return Selection(key)

    # Explicit but unavailable code can never be silently replaced by a class
    # with a compatible directory. Only offer the user an explicit selection.
    undisclosed = not architectures
    suggest = bool(architectures) and not candidates
    if undisclosed or suggest:
        require(source.kind == "transformers" and not source.config_only
                and not getattr(config, "auto_map", None), "unsupported_model")
        candidates = _registry(config)
    require(candidates, "unsupported_model")
    if not source.config_only:
        require(not getattr(config, "quantization_config", None), "unsupported_model")
        if weights is None:
            weights = inventory(source)
        require(len(candidates) * len(weights) <= MAX_COMPARISONS, "limit_exceeded")
        with torch.random.fork_rng(devices=[]):
            compatible = [key for key, cls in sorted(candidates.items()) if _compatible(cls, config, weights)]
            if not compatible and (undisclosed or suggest) and not source.component and not source.adapters:
                # A checkpoint can contain multiple task heads and only one complete
                # backbone. Do not silently substitute it for the original task.
                from transformers import AutoModel
                bases = [{"task": "feature-extraction", "className": cls.__name__}
                         for cls in _classes(AutoModel, config)
                         if cls.__name__ in candidates and _compatible(cls, config, weights, base=True)]
                if bases:
                    raise TaskSelectionRequired(bases)
    else:
        compatible = sorted(candidates)
    require(compatible, "invalid_weights")
    if len(compatible) == 1 and not suggest:
        return Selection(compatible[0], tested=len(candidates) if undisclosed else 0)
    raise TaskSelectionRequired(_choices(config, compatible))
