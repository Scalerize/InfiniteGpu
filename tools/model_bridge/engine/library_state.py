"""Reconcile a read-only parameter directory with the installed model's state.

The dictionary key is the in-memory parameter path. The Weight itself always
retains the original name, storage location and range for verification on a PC.
"""

from __future__ import annotations

from collections import defaultdict

from .contract import require
from .weight_conversions import Binding, trace_conversion
from .weights import COMPONENT_PREFIX, Weight


def _check_surplus(model, extra: dict[str, Weight]) -> None:
    """An explicitly named prediction head can omit whole auxiliary projections.

    A head still has to bind *all* its own parameters and tied groups. Never
    ignore an addition to an existing layer or a partial/ambiguous projection.
    """
    if not extra:
        return
    require(getattr(model.config, "architectures", None) == [type(model).__name__], "invalid_weights")
    modules = dict(model.named_modules())
    transient = {name for name, _ in model.named_buffers()} - set(model.state_dict())
    unused = defaultdict(dict)
    for name, weight in extra.items():
        if name in transient:
            continue
        block, _, kind = name.rpartition(".")
        require(block and block not in modules and kind in ("weight", "bias") and
                not any(part.lower().startswith("lora_") for part in block.split(".")), "invalid_weights")
        unused[block][kind] = weight
    for pair in unused.values():
        require(pair.keys() == {"weight", "bias"} and len(pair["weight"].shape) == 2 and
                pair["bias"].shape == pair["weight"].shape[:1], "invalid_weights")


def reconcile_components(models, weights: dict[str, Weight]) -> dict[str, Binding]:
    """Keep each component in its own installed library's naming scope."""
    groups = defaultdict(dict)
    for key, weight in weights.items():
        role, _, local = key.partition(".")
        require(role in models and local and weight.name == COMPONENT_PREFIX + key, "invalid_weights")
        groups[role][local] = weight
    result = {}
    for role, local in groups.items():
        model = models[role]
        scope = role + "."
        resolved = reconcile(model, local, model.state_dict(), scope)
        result.update({scope + key: item for key, item in resolved.items()})
    return result


def reconcile(model, weights: dict[str, Weight], state: dict, scope: str = "", *,
              profile_rules: tuple = ()) -> dict[str, Binding]:
    if not type(model).__module__.startswith("transformers.models."):
        return weights
    from transformers import PreTrainedModel
    from transformers.conversion_mapping import get_model_conversion_mapping
    from transformers.core_model_loading import WeightConverter, WeightRenaming, dot_natural_key, rename_source_key

    if not isinstance(model, PreTrainedModel):
        return weights
    rules = (*get_model_conversion_mapping(model), *profile_rules)
    names = [entry for entry in rules if isinstance(entry, WeightRenaming)]
    transforms = [entry for entry in rules if isinstance(entry, WeightConverter)]
    by_pattern = defaultdict(list)
    for rule in transforms:
        for pattern in rule.source_patterns:
            by_pattern[pattern].append(rule)
    mapped, extra = {}, {}
    pending = {}
    for original, weight in sorted(weights.items(), key=lambda item: dot_natural_key(item[0])):
        key, transform = rename_source_key(original, names, transforms, model.base_model_prefix, state)
        if key not in state and original in state:
            key, transform = rename_source_key(original, [], [], model.base_model_prefix, state)
        if transform is not None:
            require(key in state and len(by_pattern[transform]) == 1, "invalid_weights")
            rule = by_pattern[transform][0]
            chosen, collected = pending.setdefault(key, (rule, defaultdict(list)))
            require(chosen is rule, "invalid_weights")
            renamed, _ = rename_source_key(original, names, [])
            collected[transform].append((renamed, weight))
            continue
        require(key not in mapped and key not in extra, "invalid_weights")
        (mapped if key in state else extra)[key] = weight
    _check_surplus(model, extra)
    for key, (rule, collected) in pending.items():
        converted = trace_conversion(model, key, rule, collected, state, scope)
        require(mapped.keys().isdisjoint(converted), "invalid_weights")
        mapped.update(converted)
    return mapped
