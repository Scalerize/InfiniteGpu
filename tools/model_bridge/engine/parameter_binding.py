"""Match physical storage, preserving absent inference-only parameters for a graph liveness proof."""

from __future__ import annotations

import contextlib
from typing import Any

import torch
from torch import nn

from .contract import require
from .weight_conversions import Binding
from .weights import Weight


def empty(enabled: bool):
    if not enabled:
        return contextlib.nullcontext()
    # Keep generated buffers such as token positions real. Registered parameters
    # go straight to meta and are never initialized from a placeholder payload.
    from accelerate import init_empty_weights
    return init_empty_weights(include_buffers=False)


def matches(model: nn.Module, weights: dict[str, Weight], *, components=False, allow_unread=False):
    """Match only metadata. A probe cannot install or replace model tensors."""
    state = model.state_dict()
    if any(key not in state or weight.shape != tuple(state[key].shape) for key, weight in weights.items()):
        from .library_state import reconcile, reconcile_components
        weights = reconcile_components(model, weights) if components else reconcile(model, weights, state)
    aliases = {}
    groups = []
    used = set()
    for key, tensor in (*model.named_parameters(remove_duplicate=False), *model.named_buffers(remove_duplicate=False)):
        if key in state:
            aliases.setdefault(id(tensor), (tensor, []))[1].append(key)
    for tensor, names in aliases.values():
        hits = [weights[k] for k in names if k in weights]
        if (not hits and allow_unread and len(names) == 1 and isinstance(tensor, nn.Parameter)
                and tensor.is_floating_point()):
            groups.append((tensor, names, None))
            continue
        require(hits, "invalid_weights")
        weight = hits[0]
        # The model proves the tie. Only exact physical aliases from the
        # same native directory can satisfy it with multiple stored names.
        # A conversion, separate clone or matching shape alone is ambiguous.
        if len(hits) > 1:
            require(isinstance(weight, Weight) and all(weight.shares_view(w) for w in hits[1:]), "invalid_weights")
        require(weight.shape == tuple(tensor.shape) and weight.bytes > 0, "invalid_weights")
        dtype = getattr(torch, weight.dtype)
        # Permit floating storage precision chosen by the author. Changing an
        # integer buffer to a floating parameter would change the program.
        require(dtype == tensor.dtype or (dtype.is_floating_point and tensor.is_floating_point()), "invalid_weights")
        groups.append((tensor, names, weight))
        used.update(map(id, hits))
    require(used == {id(value) for value in weights.values()}, "invalid_weights")
    return groups


def bind_external(model: nn.Module, weights: dict[str, Weight], *,
                  components: bool = False, pending: set[str] | None = None) -> tuple[dict[str, Binding], Any]:
    """Bind the physical checkpoint once per alias group, retaining a fake CPU tensor."""
    from torch._subclasses.fake_tensor import FakeTensorMode

    groups = matches(model, weights, components=components, allow_unread=pending is not None)
    mode = FakeTensorMode(allow_non_fake_inputs=True)
    bound = {}
    for tensor, names, weight in groups:
        if weight is None:
            # There are no bytes or initialized values for these tensors.
            # The export is rejected unless all consumers are eliminated.
            require(pending is not None and len(pending) < 128, "invalid_weights")
            pending.add(names[0])
            abstract = torch.empty_like(tensor, device="meta")
        else:
            abstract = torch.empty(weight.shape, dtype=getattr(torch, weight.dtype), device="meta")
        fake = mode.fake_tensor_converter.from_meta_and_device(mode, abstract, torch.device("cpu"))
        if isinstance(tensor, nn.Parameter):
            fake = nn.Parameter(fake, requires_grad=tensor.requires_grad)
        for key in names:
            parent, _, leaf = key.rpartition(".")
            setattr(model.get_submodule(parent), leaf, fake)
            if weight is not None:
                bound[key] = weight
    require(bound, "invalid_weights")
    return bound, mode
