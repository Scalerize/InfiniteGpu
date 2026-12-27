"""Versioned, offline upgrades of structural library checkpoint formats.

A profile certifies a complete source dialect. It cannot nominate arbitrary
code, bypass weight binding or authorize a different requested architecture.
"""

from __future__ import annotations

from dataclasses import dataclass

from . import timesfm_original
from .contract import MAX_METADATA, Source, decode, read_limited, require
from .weight_conversions import LogicalWeight
from .weights import Weight

PROFILES = (timesfm_original,)


@dataclass(frozen=True)
class Upgrade:
    profile: object
    metadata: dict
    config: object
    weights: dict[str, Weight]

    def bind(self, model) -> dict:
        from .library_state import reconcile

        require(type(model).__name__ == self.profile.TARGET, "unsupported_model")
        # A profile renames the original physical directory. Existing
        # Transformers renamings and structural conversions run afterwards.
        layout, rules = self.profile.layout(self.metadata)
        require(layout.keys() == self.weights.keys() and len(set(layout.values())) == len(layout),
                "invalid_weights")
        aliases = {name: self.weights[key] for key, name in layout.items()}
        return reconcile(model, aliases, model.state_dict(), profile_rules=rules)

    def verify(self, bindings) -> dict:
        # Count a tied parameter once. Every originating record must reach the
        # complete bound state either directly or via an installed conversion.
        seen, logical = set(), set()
        for binding in bindings.values():
            logical.add(id(binding))
            sources = binding.conversion.sources if isinstance(binding, LogicalWeight) else (binding,)
            seen.update(id(weight) for weight in sources)
        require(seen == {id(value) for value in self.weights.values()}, "invalid_weights")
        return {"version": 1, "method": self.profile.METHOD, "upstream": self.profile.UPSTREAM,
                "sourceType": self.metadata["model_type"], "sourceClass": self.metadata["architectures"][0],
                "targetType": self.config.model_type, "physical": len(seen), "logical": len(logical)}


def select(source: Source, weights: dict[str, Weight]) -> Upgrade | None:
    if source.kind != "transformers" or not source.external:
        return None
    possible = [profile for profile in PROFILES if profile.candidate(weights)]
    if not possible:
        return None
    data = decode(read_limited(source.path / "config.json", MAX_METADATA))
    require(type(data) is dict, "invalid_source")
    found = [profile for profile in possible if profile.matches(data)]
    if not found:
        return None
    require(len(found) == 1, "unsupported_model")
    profile, = found
    require(source.entry in (None, profile.TARGET) and source.task in (None, "auto")
            and not source.adapters and not source.processor, "unsupported_model")
    return Upgrade(profile, data, profile.configuration(data, weights), weights)


def verify_export(record: dict, bindings: dict, conversions: list) -> None:
    require(len(bindings) == record["physical"], "invalid_weights")
    profile, = (p for p in PROFILES if p.METHOD == record["method"])
    profile.verify_export(record, conversions)
