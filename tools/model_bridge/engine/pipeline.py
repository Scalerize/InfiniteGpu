"""Capture the tensor path of an installed, bounded Diffusers pipeline once."""

from __future__ import annotations

import copy
import inspect
from dataclasses import replace

import torch
from torch import nn
from torch.fx.experimental.proxy_tensor import make_fx

from .contract import Limits, MIB, Request, TensorInput, byte_count, require
from .diffusion_index import pipeline_index
from .pipeline_contract import latent_shape
from .pipeline_text import TextPorts, prepare
from .sources import Ports, Program, _bind_external, _pipeline
from .weights import COMPONENT_PREFIX, Snapshot


def assemble(cls, index: dict, components: dict):
    """Call the installed constructor without a second library/model lookup."""
    params = inspect.signature(cls.__init__).parameters
    require(components.keys() <= params.keys(), "unsupported_model")
    if "requires_safety_checker" in params:
        required = index.get("requires_safety_checker", params["requires_safety_checker"].default)
        require(required is False or "safety_checker" in components, "unsupported_model")
    values = dict(components)
    for key, param in params.items():
        if key == "self" or key in components or param.kind in (param.VAR_KEYWORD, param.VAR_POSITIONAL):
            continue
        if key in index and (index[key] is None or type(index[key]) in (int, float, bool)):
            values[key] = index[key]
        elif index.get(key) == [None, None] and key in getattr(cls, "_optional_components", ()):
            values[key] = None
        else:
            require(param.default is not inspect.Parameter.empty, "invalid_source")
    pipe = cls(**values)
    pipe.set_progress_bar_config(disable=True)
    return pipe


def _rgb_preprocessing(pipe):
    """The host supplies RGB floats in [0,1], with no legacy range guessing."""
    processor = getattr(pipe, "video_processor", None)
    require(processor is not None and processor.config.do_normalize
            and not processor.config.do_binarize and processor.config.vae_latent_channels != 3,
            "unsupported_model")
    # Keep Diffusers' exact transform and its output postprocessing. Isolate
    # only the deprecated data-dependent check for negative input pixels.
    fixed = copy.deepcopy(processor)
    fixed.register_to_config(do_normalize=False)

    def preprocess(*args, **kwargs):
        return processor.normalize(fixed.preprocess(*args, **kwargs))

    processor.preprocess = preprocess


class _TensorPath(nn.Module):
    def __init__(self, pipe, networks, text: TextPorts, specs: tuple[TensorInput, ...], profile):
        super().__init__()
        self.networks = networks
        self.pipe = pipe
        self.text = text
        self.keys = tuple(item.name for item in specs)
        self.output = "frames" if "num_frames" in profile else "images"
        self.options = {k: v for k, v in profile.items() if k not in ("prompt", "negative_prompt")}
        if "max_sequence_length" not in inspect.signature(pipe.__call__).parameters:
            self.options.pop("max_sequence_length", None)
        self.options["output_type"] = "pt"
        required = {"prompt_embeds", "negative_prompt_embeds", "latents", *self.options}
        if "image" in self.keys:
            required.add("image")
            _rgb_preprocessing(pipe)
        require(required <= inspect.signature(pipe.__call__).parameters.keys(), "unsupported_model")

    def forward(self, *values):
        tensors = dict(zip(self.keys, values, strict=True))
        conditioning = {"prompt_embeds": self.text.encode(self.networks["text_encoder"], tensors, 0)}
        if "negative_input_ids" in tensors:
            conditioning["negative_prompt_embeds"] = self.text.encode(self.networks["text_encoder"], tensors, 1)
        if "image" in tensors:
            conditioning["image"] = tensors["image"]
        result = self.pipe(latents=tensors["latents"], **conditioning, **self.options)
        return result[self.output].float()


def _ports(pipe, profile, text: TextPorts, image: bool, limits):
    specs = text.specs()
    specs.append(TensorInput("latents", "float32", latent_shape(pipe, profile)))
    if image:
        specs.append(TensorInput("image", "float32", (1, 3, profile["height"], profile["width"])))
    require(sum(byte_count(t.dtype, t.shape) for t in specs) <= limits.input_mib * MIB, "limit_exceeded")
    return tuple(specs)


def _fake(mode, spec: TensorInput):
    template = torch.empty(spec.shape, dtype=getattr(torch, spec.dtype), device="meta")
    return mode.fake_tensor_converter.from_meta_and_device(mode, template, torch.device("cpu"))


def _check_path(graph, bound: set[str]):
    """Only clock values independent of inputs/parameters may reach Python."""
    live = set()
    for node in graph.nodes:
        if node.op == "placeholder" or (node.op == "get_attr" and node.target in bound):
            live.add(node)
        if any(source in live for source in node.all_input_nodes):
            live.add(node)
            require(node.target not in (torch.ops.aten._local_scalar_dense.default, torch.ops.aten.item.default),
                    "dynamic_required")
        if torch.Tag.nondeterministic_seeded in getattr(node.target, "tags", ()):
            # Attention kernels also have this tag when dropout is disabled.
            arguments = node.target._schema.arguments
            drop = next((node.args[i] if i < len(node.args) else
                         node.kwargs.get(a.name, a.default_value)
                         for i, a in enumerate(arguments) if a.name == "dropout_p"), None)
            require(drop == 0, "dynamic_required")


def _trace(module, args, bindings: dict):
    from torch._subclasses.fake_tensor import FakeTensor

    by_identity = {
        id(tensor): bindings[key]
        for key, tensor in (*module.networks.named_parameters(), *module.networks.named_buffers())
        if key in bindings
    }
    # Keep the installed eager scheduler with its CPU clock. All user tensors
    # and model parameters are fake so no user value can select a Python path.
    # Decompose nearest-exact with the official ATen implementation. The
    # default ONNX nearest operator uses a different rounding convention.
    decompositions = torch._decomp.get_decompositions([
        getattr(torch.ops.aten, f"_upsample_nearest_exact{rank}d").default for rank in (1, 2, 3)
    ])
    graph = make_fx(module, tracing_mode="real", decomposition_table=decompositions,
                    _error_on_data_dependent_ops=False)(*args)
    require(len(graph.graph.nodes) <= 100_000, "limit_exceeded")
    traced = {}
    for key, tensor in (*graph.named_parameters(), *graph.named_buffers()):
        if id(tensor) in by_identity:
            traced[key] = by_identity[id(tensor)]
        else:
            require(not isinstance(tensor, FakeTensor), "unsupported_state")
    _check_path(graph.graph, set(traced))
    graph.graph.eliminate_dead_code()
    graph.recompile()
    return graph, traced


@torch.no_grad()
def capture_pipeline(request: Request, snapshot: Snapshot, limits: Limits) -> Program:
    source, profile = request.source, request.constants
    index = pipeline_index(source.path)
    require(index is not None and snapshot.external, "invalid_source")
    pipe = _pipeline(source, index)
    roles = {h.component for h in source.external}
    models = nn.ModuleDict({k: v for k, v in pipe.components.items() if isinstance(v, nn.Module)}).eval()
    require(roles == set(models) and "text_encoder" in models, "invalid_weights")
    weights = {k.removeprefix(COMPONENT_PREFIX): v for k, v in snapshot.external.items()}
    require(all(k.startswith(COMPONENT_PREFIX) for k in snapshot.external), "invalid_weights")
    bindings, mode = _bind_external(models, weights, components=True)
    text = prepare(pipe, profile)
    profile = profile | {"max_sequence_length": len(text.values["input_ids"])}
    inputs = _ports(pipe, profile, text, source.task == "image-to-video", limits)
    module = _TensorPath(pipe, models, text, inputs, profile).eval()
    args = tuple(_fake(mode, item) for item in inputs)
    graph, traced = _trace(module, args, bindings)
    evidence = {
        "className": type(pipe).__name__, "scheduler": type(pipe.scheduler).__name__,
        "components": sorted(roles), "tokens": text.values, "paddingMasked": list(text.masking),
        "profile": {k: v for k, v in profile.items() if k not in ("prompt", "negative_prompt")},
    }
    resolved = replace(request, inputs=inputs, outputs=(module.output,), constants={}, positional=True)
    # FX lifts module parameters into synthetic slots. Expose the installed
    # modules' original state paths in the proof, qualified by their roles.
    return Program(resolved, Ports(graph, resolved), args, traced, [], pipeline=evidence, library_state=models)
