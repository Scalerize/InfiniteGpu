"""Read local Diffusers component declarations without following repository pointers."""

from __future__ import annotations

from pathlib import Path

from .contract import MAX_METADATA, decode, name, read_limited, require

INDEXES = ("modular_model_index.json", "model_index.json")


def pipeline_index(root: Path) -> dict | None:
    for file in INDEXES:
        path = root / file
        if not path.is_file():
            continue
        index = decode(read_limited(path, MAX_METADATA), "invalid_source")
        require(not index.get("auto_map") and not index.get("custom_pipeline"), "unsafe_source")
        if file == INDEXES[0]:
            name(index.get("_blocks_class_name"))
        return index
    return None


def component(index: dict, key: str) -> tuple[str, str]:
    name(key)
    item = index.get(key)
    require(type(item) is list and len(item) in (2, 3), "invalid_source")
    library, entry = item[:2]
    require(library in ("transformers", "diffusers"), "unsafe_source")
    name(entry)
    if len(item) == 3:
        # ComponentSpec also contains repository, variant and revision hints.
        # These are inert. Only the already pinned directory named by the
        # component key is read. Never pass the spec to an automatic loader.
        spec = item[2]
        require(type(spec) is dict and spec.keys() <= {
            "type_hint", "pretrained_model_name_or_path", "repo", "subfolder", "variant", "revision"
        } and spec.get("type_hint", item[:2]) == item[:2] and
            spec.get("subfolder") in (None, key), "unsafe_source")
        require(all(value is None or type(value) is str for k, value in spec.items() if k != "type_hint"),
                "unsafe_source")
    return library, entry
