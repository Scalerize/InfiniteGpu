"""Resolve approved modules and installed library classes from a local snapshot."""

from __future__ import annotations

import inspect
import linecache
import sys
import types
from collections.abc import Mapping
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Any

import numpy as np
import torch
from torch import nn

from . import cache_call, cache_contract
from .contract import (
    BridgeError, Limits, MAX_METADATA, Request, Source, TextProcessor, decode, name, read_limited,
    require, unique,
)
from .signatures import automatic_inputs
from .processing import Prepared, inputs as processed_inputs
from .diagnostics import installed, parameters, stage
from .diffusion_index import component as declared_component, pipeline_index
from .model_registry import automatic, for_task, selected_base
from .parameter_binding import bind_external as _bind_external, empty as _empty
from .structured_inputs import arguments
from .tensors import read_inputs, trace_inputs
from .weight_conversions import Binding
from .weights import Snapshot


def _module(source: Source) -> nn.Module:
    # Compile the exact approved bytes. Never import path siblings or execute
    # bytes read a second time after the caller's trust check.
    script = types.ModuleType("approved_model")
    script.__file__ = "<approved_model.py>"
    sys.modules[script.__name__] = script
    text = source.code.decode("utf-8-sig")
    linecache.cache[script.__file__] = (len(text), None, text.splitlines(True), script.__file__)
    exec(compile(text, script.__file__, "exec", dont_inherit=True), script.__dict__)
    entry = getattr(script, source.entry, None)
    model = entry if isinstance(entry, nn.Module) else entry() if callable(entry) else None
    require(isinstance(model, nn.Module), "invalid_source")
    if source.weights:
        from safetensors.torch import load_model
        try:
            load_model(model, str(source.weights), strict=True, device="cpu")
        except Exception as error:
            raise BridgeError("invalid_weights") from error
    return model


def _installed(library, key: str, bases: tuple[type, ...]) -> type:
    cls = getattr(library, name(key), None)
    require(inspect.isclass(cls) and cls.__module__.startswith(library.__name__ + ".")
            and issubclass(cls, bases), "unsupported_model")
    return cls


def _validated_load(loaded) -> nn.Module:
    model, info = loaded
    require(not any(info.get(k) for k in ("missing_keys", "unexpected_keys", "mismatched_keys",
                                        "error_msgs", "conversion_errors")), "invalid_weights")
    return model


def _transformer(source: Source, path: Path, entry: str | None, weights=None, *, config=None):
    import transformers
    from transformers import AutoConfig, PreTrainedModel
    from transformers.models.auto.auto_factory import _BaseAutoModelClass

    opts = {"local_files_only": True, "trust_remote_code": False}
    if config is None:
        config = AutoConfig.from_pretrained(str(path), **opts)
    # Explicit task/class selection precedes any weight-based discovery.
    resolution = None
    architectures = getattr(config, "architectures", None) or []
    require(type(architectures) in (tuple, list), "invalid_source")
    config._attn_implementation = "eager"
    if isinstance(source.processor, TextProcessor) and source.processor.max_new_tokens:
        from .generation import resolve_head
        entry = resolve_head(config, source.task, entry)
    elif source.kind == "transformers" and source.task not in (None, "auto"):
        entry = for_task(source.task, config, entry)
    if not entry:
        selected = automatic(source, config, architectures, weights)
        entry, resolution = selected.entry, selected.evidence
    cls = _installed(transformers, entry, (PreTrainedModel, _BaseAutoModelClass))
    if source.config_only or source.external:
        require(not getattr(config, "quantization_config", None), "unsupported_model")
        with _empty(bool(source.external)):
            if issubclass(cls, _BaseAutoModelClass):
                model = cls.from_config(config, trust_remote_code=False)
            else:
                model = cls(config)
        # Re-establish ties after empty parameter registration.
        model.tie_weights()
        if source.external and model._can_set_experts_implementation():
            # Transformers' batched path expresses the same expert routing
            # using regular tensor operations, including data-dependent ids.
            model.set_experts_implementation("batched_mm")
        return model, resolution
    return _validated_load(cls.from_pretrained(
        str(path), config=config, use_safetensors=True, output_loading_info=True,
        dtype="auto", attn_implementation="eager", **opts,
    )), resolution


def _diffusion_model(source: Source, path: Path, entry: str | None):
    import diffusers
    from diffusers import ModelMixin

    spec = decode(read_limited(path / "config.json", MAX_METADATA), "invalid_source")
    cls = _installed(diffusers, entry or spec.get("_class_name"), (ModelMixin,))
    if source.config_only or source.external:
        with _empty(bool(source.external)):
            return cls.from_config(spec)
    return _validated_load(cls.from_pretrained(
        str(path), local_files_only=True, use_safetensors=True, output_loading_info=True,
    ))


def _pipeline_class(index: dict, task: str | None, *, related: bool = False) -> str:
    declared = name(index.get("_class_name"))
    if task in (None, "auto"):
        return declared
    from diffusers.pipelines import auto_pipeline

    token = task.replace("-to-", "2").replace("-", "_").upper()
    if token == "INPAINTING":
        token = "INPAINT"
    registry = getattr(auto_pipeline, f"AUTO_{token}_PIPELINES_MAPPING", None)
    require(registry is not None, "unsupported_model")
    selected = auto_pipeline._get_task_class(registry, declared, throw_error_if_not_exist=False)
    if selected is None and related:
        # A library family can use a distinct registry key per task. Accept
        # only an unambiguous sibling in that installed pipeline package.
        import diffusers
        original = _installed(diffusers, declared, (diffusers.DiffusionPipeline,))
        package = original.__module__.rpartition(".")[0]
        siblings = {candidate for candidate in registry.values()
                    if candidate.__module__.rpartition(".")[0] == package}
        if len(siblings) == 1:
            selected = siblings.pop()
    require(selected is not None, "unsupported_model")
    return selected.__name__


def _modular_blocks(index: dict, task: str | None):
    import diffusers
    from diffusers import ModularPipeline, ModularPipelineBlocks

    cls = _installed(diffusers, index.get("_class_name"), (ModularPipeline,))
    entry = index.get("_blocks_class_name")
    require(entry == cls.default_blocks_name, "unsupported_model")
    blocks = _installed(diffusers, entry, (ModularPipelineBlocks,))()
    if task not in (None, "auto"):
        require(task in blocks.available_workflows, "unsupported_model")
        blocks = blocks.get_workflow(task)
    return cls, blocks


def _pipeline(source: Source, index: dict):
    import diffusers
    import transformers
    from diffusers import DiffusionPipeline, ModelMixin, SchedulerMixin
    from diffusers.pipelines.pipeline_loading_utils import LOADABLE_CLASSES
    from transformers import AutoTokenizer, PreTrainedModel
    from transformers.models.auto.auto_factory import _BaseAutoModelClass

    modular = "_blocks_class_name" in index
    if modular:
        require(not source.pipeline, "unsupported_model")
        cls, blocks = _modular_blocks(index, source.task)
        require(source.entry in (None, cls.__name__), "unsupported_model")
        needed = {s.name for s in blocks.expected_components if s.default_creation_method == "from_pretrained"}
        require(needed and needed <= index.keys(), "invalid_source")
    else:
        entry = _pipeline_class(index, source.task, related=source.pipeline)
        require(not source.task or source.entry in (None, entry), "unsupported_model")
        cls = _installed(diffusers, source.entry or entry, (DiffusionPipeline,))
        needed = set(index)
    components = {}
    for key, spec in index.items():
        if key.startswith("_") or type(spec) is not list or key not in needed:
            continue
        name(key)
        if spec == [None, None]:
            continue
        kind, entry = declared_component(index, key)
        require(modular or len(spec) == 2, "invalid_source")
        path = source.path / key
        require(path.is_dir(), "invalid_source")
        # A pipeline's default from_pretrained can emit a warning and fill
        # missing weights randomly. Require an exact load for each network,
        # then let the installed pipeline assemble schedulers and processors.
        if kind == "diffusers":
            component = _installed(diffusers, entry, (ModelMixin, SchedulerMixin))
            if issubclass(component, ModelMixin):
                components[key] = _diffusion_model(source, path, entry)
            elif modular or source.pipeline:
                components[key] = component.from_pretrained(str(path), local_files_only=True)
        else:
            allowed = tuple(base for key in LOADABLE_CLASSES["transformers"]
                            if inspect.isclass(base := getattr(transformers, key, None)))
            component = _installed(transformers, entry, (*allowed, _BaseAutoModelClass, AutoTokenizer))
            if issubclass(component, (PreTrainedModel, _BaseAutoModelClass)):
                components[key], _ = _transformer(source, path, entry)
            elif modular or source.pipeline:
                components[key] = component.from_pretrained(str(path), local_files_only=True, trust_remote_code=False)
    require(components, "invalid_weights")
    if source.pipeline:
        from .pipeline import assemble
        return assemble(cls, index, components)
    if modular:
        require(needed == components.keys(), "invalid_source")
        # Build using only library-owned blocks and validated local objects.
        # No model index may select executable files or cause a second fetch.
        pipe = cls(blocks=blocks)
        pipe.update_components(**components)
        return pipe
    return cls.from_pretrained(str(source.path), local_files_only=True, use_safetensors=True,
                               trust_remote_code=False, **components)


def _diffusion(source: Source, exporting: bool):

    path = source.path
    entry = source.entry
    index = pipeline_index(path)
    if index is not None:
        if source.component:
            if source.task not in (None, "auto") and "_blocks_class_name" in index:
                _, blocks = _modular_blocks(index, source.task)
                require(source.component in {s.name for s in blocks.expected_components}, "invalid_source")
            elif source.task:
                # Resolve the task using Diffusers' registered pipeline class.
                # The actual network still comes from the component declaration.
                _pipeline_class(index, source.task)
            library, declared = declared_component(index, source.component)
            path = path / source.component
            require(path.is_dir(), "invalid_source")
            require(entry in (None, declared), "invalid_source")
            entry = declared
            if library == "transformers":
                return _transformer(source, path, entry)[0]
        else:
            require(not exporting, "dynamic_required")
            require(not source.config_only and not source.external, "invalid_weights")
            return _pipeline(source, index)
    require(source.component is None or index is not None, "invalid_source")
    return _diffusion_model(source, path, entry)


def _call(model, values: tuple, keys: tuple[str, ...], constants: dict, positional: bool, operation: str | None,
          input_tree=None):
    if operation == "decode":
        return model.decode(values[0])
    if operation == "encode":
        encoded = model.encode(values[0])
        if hasattr(encoded, "latent_dist"):
            # Use the deterministic posterior mode. A sampling step, if
            # needed, is a separate operation with its own source of noise.
            return {"latents": encoded.latent_dist.mode()}
        return encoded
    if input_tree is not None:
        args, kwargs = arguments(input_tree, dict(zip(keys, values, strict=True)))
        cache = cache_contract.specification(input_tree)
        if cache:
            return cache_call.forward(model, cache["kind"], **kwargs, **constants)
        return model(*args, **kwargs, **constants)
    if positional:
        return model(*values, **constants)
    return model(**dict(zip(keys, values, strict=True)), **constants)


def _arguments(model, request: Request, limits: Limits, external, exporting: bool):
    source = request.source
    with stage(source, "signature", model=model):
        if exporting and not request.inputs and installed(source):
            return automatic_inputs(model, request, limits, external)
        if exporting and installed(source) and not source.operation and isinstance(model, nn.Module):
            if cache_contract.specification(request.input_tree):
                cache_contract.validate_model(request, model, limits)
            # Validate explicit call structure before tracing. Do not inspect
            # model instances to populate diagnostic fields.
            try:
                signature = inspect.signature(model.forward)
            except (TypeError, ValueError):
                return request, read_inputs(request, limits)
            supplied = dict.fromkeys(item.name for item in request.inputs)
            try:
                if request.input_tree is not None:
                    args, kwargs = arguments(request.input_tree, supplied)
                    signature.bind(*args, **kwargs, **request.constants)
                elif request.positional:
                    signature.bind(*supplied.values(), **request.constants)
                else:
                    signature.bind(**supplied, **request.constants)
            except TypeError as error:
                raise BridgeError("invalid_signature") from error
        return request, read_inputs(request, limits)


def _automatic_outputs(request: Request, output: Any) -> Request:
    if isinstance(output, torch.Tensor):
        names = ["output"]
    elif isinstance(output, Mapping):
        names = [name(k) for k, v in output.items() if isinstance(v, torch.Tensor)]
    elif isinstance(output, (tuple, list)):
        names = [f"output{i}" for i in range(len(output))]
    else:
        raise BridgeError("invalid_signature")
    require(names and len(names) <= 128, "invalid_signature")
    keys = [t.name for t in request.inputs]
    renamed = {f"output_{k}": k for k in names if k in keys and isinstance(output, Mapping)}
    outputs = tuple(f"output_{key}" if key in keys else key for key in names)
    unique(keys + list(outputs))
    return replace(request, outputs=outputs, output_paths=renamed)


def _project(raw, names, selectors, pipeline: bool = False):
    if pipeline and isinstance(getattr(raw, "values", None), dict):
        raw = raw.values
    if isinstance(raw, torch.Tensor):
        if len(names) != 1 or selectors:
            raise BridgeError("invalid_signature")
        return (raw,)
    result = []
    for i, key in enumerate(names):
        if key in selectors:
            leaf = raw
            for part in selectors[key].split("."):
                leaf = leaf[int(part)] if isinstance(leaf, (tuple, list)) else leaf[part]
        elif isinstance(raw, Mapping):
            leaf = raw[key]
        elif isinstance(raw, (tuple, list)) and len(raw) == len(names):
            leaf = raw[i]
        else:
            raise BridgeError("invalid_signature")
        if pipeline and isinstance(leaf, np.ndarray):
            require(not leaf.dtype.hasobject and leaf.dtype.isnative, "invalid_signature")
            leaf = torch.from_numpy(np.ascontiguousarray(leaf) if leaf.ndim else leaf)
        if not isinstance(leaf, torch.Tensor):
            raise BridgeError("invalid_signature")
        result.append(leaf)
    return tuple(result)


class Ports(nn.Module):
    def __init__(self, module, request: Request):
        super().__init__()
        self.inner = module
        self.pipeline = not isinstance(module, nn.Module)
        self.keys = tuple(item.name for item in request.inputs)
        self.constants = request.constants
        self.positional = request.positional
        self.operation = request.source.operation
        self.input_tree = request.input_tree
        self.names = request.outputs
        self.selectors = request.output_paths
        self.loss_index = self.names.index(request.training.loss) if request.training else None

    def forward(self, *values):
        raw = _call(self.inner, values, self.keys, self.constants, self.positional, self.operation, self.input_tree)
        values = _project(raw, self.names, self.selectors, self.pipeline)
        # Only the scalar loss seeds autograd. Detaching auxiliary views here
        # leaves the loss computation intact and gives AOT a unique objective.
        if self.loss_index is not None:
            return tuple(v if i == self.loss_index else v.detach() for i, v in enumerate(values))
        return values


@dataclass(frozen=True)
class Program:
    request: Request
    module: Ports
    arguments: tuple[torch.Tensor, ...]
    bindings: dict[str, Binding]
    adapters: list[dict]
    pipeline: dict | None = None
    library_state: nn.Module | None = None
    processor: Prepared | None = None
    resolution: dict | None = None
    pending: frozenset[str] = frozenset()
    checkpoint_conversion: dict | None = None


def load(request: Request, snapshot: Snapshot, limits: Limits, exporting: bool, *,
         compute_float32: bool = False) -> Program:
    source = request.source
    torch.manual_seed(request.seed)
    if source.pipeline:
        from .pipeline import capture_pipeline
        require(exporting, "invalid_source")
        return capture_pipeline(request, snapshot, limits)
    resolution, upgrade = None, None
    if source.kind == "module":
        with _empty(bool(source.external)):
            model = _module(source)
    elif source.kind == "transformers":
        from .checkpoint_profiles import select
        upgrade = select(source, snapshot.external)
        if upgrade:
            require(exporting and not compute_float32 and not request.training, "invalid_training")
            if request.inputs:
                # Manual signatures must reproduce the registered program's
                # input semantics to claim its checkpoint conversion.
                with stage(source, "signature"):
                    request = upgrade.profile.manual_signature(upgrade.config, request, limits)
        model, resolution = _transformer(source, source.path, source.entry, snapshot.external or None,
                                         config=upgrade.config if upgrade else None)
    else:
        model = _diffusion(source, exporting)
    if source.operation:
        from diffusers import ModelMixin
        require(isinstance(model, ModelMixin) and type(model).__module__.startswith("diffusers.")
                and callable(getattr(model, source.operation, None)), "unsupported_model")
        require(not request.constants and len(request.inputs) <= 1, "invalid_signature")
    external = upgrade.bind(model) if upgrade else snapshot.external
    scoped = None
    if (source.kind == "transformers" and external and not upgrade and not source.component
            and not snapshot.adapters and source.task == "feature-extraction"):
        scoped = selected_base(model, external)
        if scoped is not None:
            external = scoped
    adapters = []
    if snapshot.adapters:
        from .adapters import adapt
        external, adapters = adapt(model, source, snapshot)
    if compute_float32:
        # Capture the evaluation program at the optimizer's precision. Keep
        # immutable storage records untouched for the actual external ports.
        from .frozen_state import compute_weight
        require(exporting and external and not source.pipeline, "invalid_training")
        model.float()
        external = {key: compute_weight(w) for key, w in external.items()}
    # Keep generation seeds independent of how a loader initialized state.
    torch.manual_seed(request.seed)
    if isinstance(model, nn.Module):
        model.train(request.training is not None)
    else:
        require(not request.training and not exporting, "invalid_training")
    if request.training and request.training.parameters is not None:
        selected = set(request.training.parameters)
        available = dict(model.named_parameters())
        parameters(source, request.training.parameters, available)
        for key, param in available.items():
            param.requires_grad_(key in selected)
    processor = None
    if source.processor:
        with stage(source, "processor", fallback="unsupported_processor"):
            request, args, processor = processed_inputs(model, request, limits, external)
    else:
        request, args = _arguments(model, request, limits, external, exporting)
    if exporting and request.dimensions:
        args = trace_inputs(request, args, limits)
    if source.operation:
        require(len(args) == 1, "invalid_signature")
    bindings = {}
    pending = set()
    if external:
        require(not request.training, "invalid_training")
        if (source.kind == "transformers" and scoped is None and exporting and not compute_float32
                and not request.training and not adapters and not source.component and not upgrade):
            bindings, mode = _bind_external(model, external, pending=pending)
        else:
            bindings, mode = _bind_external(model, external)
        args = tuple(mode.from_tensor(value) for value in args)
    if not request.outputs:
        require(isinstance(model, nn.Module) and exporting, "invalid_signature")
        with torch.no_grad(), stage(source, "signature", model=model, fallback="invalid_signature"):
            example = _call(model, args, tuple(t.name for t in request.inputs), request.constants,
                            request.positional, source.operation, request.input_tree)
            request = _automatic_outputs(request, example)
    return Program(request, Ports(model, request), args, bindings, adapters,
                   processor=processor, resolution=resolution, pending=frozenset(pending),
                   checkpoint_conversion=upgrade.verify(bindings) if upgrade else None)
