"""Generate declarative ONNX history and version-pinned ATen schemas.

This tool runs at development time, in a fresh pinned interpreter. Neither
framework is necessary to read the resulting gzip-compressed UTF-8 JSON.
The registry describes public signatures only and confers no kernel support.
See SCHEMA-NOTICES.txt for sources, adaptations and redistribution terms.
"""

from __future__ import annotations

import argparse
import gzip
import hashlib
import io
import json
from pathlib import Path

import onnx
import torch

HERE = Path(__file__).resolve().parent
DESTINATION = HERE / "schemas-v1.json.gz"
EXPECTED = {"onnx": "1.21.0", "torch": "2.10.0+cpu"}


def default_text(value) -> str:
    if isinstance(value, bytes):
        return value.decode("utf-8")
    if isinstance(value, str):
        return value
    if isinstance(value, (tuple, list)):
        value = [item.decode("utf-8") if isinstance(item, bytes) else item for item in value]
    # Values are descriptive text, not expressions for a consumer to evaluate.
    if isinstance(value, float):
        return repr(value)
    return json.dumps(value, separators=(",", ":"), allow_nan=False, ensure_ascii=True)


def onnx_value(position: int, value) -> dict:
    option = {"Single": "required", "Optional": "optional", "Variadic": "variadic"}[value.option.name]
    data = {"name": value.name, "type": value.type_str, "position": position, "option": option}
    if option == "variadic":
        data.update(minArity=value.min_arity, homogeneous=value.is_homogeneous)
    return data


def onnx_attribute(name: str, attribute) -> dict:
    default = attribute.default_value
    has_default = bool(default.ByteSize())
    data = {"name": name, "type": attribute.type.name,
            "required": attribute.required, "hasDefault": has_default}
    if has_default:
        data["default"] = default_text(onnx.helper.get_attribute_value(default))
    return data


def onnx_schema(schema) -> dict:
    return {
        "dialect": "onnx", "domain": schema.domain, "name": schema.name, "overload": "",
        "since": schema.since_version, "deprecated": schema.deprecated, "mutable": False,
        "inputs": [onnx_value(i, v) for i, v in enumerate(schema.inputs)],
        "outputs": [onnx_value(i, v) for i, v in enumerate(schema.outputs)],
        "attributes": [onnx_attribute(key, v) for key, v in sorted(schema.attributes.items())],
        "types": {t.type_param_str: sorted(t.allowed_type_strs) for t in schema.type_constraints},
    }


def contains_tensor(kind) -> bool:
    return kind.kind() == "TensorType" or any(contains_tensor(item) for item in kind.containedTypes())


def aten_value(position: int, value, *, output: bool = False) -> dict:
    kind = value.real_type
    has_default = value.has_default_value()
    name = value.name or ("result" if output else "argument") + str(position)
    data = {"name": name, "type": str(kind), "position": position}
    if output or contains_tensor(value.type):
        data["option"] = "optional" if has_default else "required"
    else:
        data.update(required=not has_default, hasDefault=has_default)
    if has_default:
        data.update(hasDefault=True, default=default_text(value.default_value))
    if kind.kind() == "OptionalType":
        data["nullable"] = True
        kind = kind.getElementType()
    if kind.kind() == "ListType":
        data["list"] = True
    if value.N is not None:
        data["arity"] = value.N
    if value.kwarg_only:
        data["keywordOnly"] = True
    if value.is_out:
        data["out"] = True
    alias = value.alias_info
    if alias is not None:
        data["alias"] = {"before": sorted(alias.before_set), "after": sorted(alias.after_set),
                         "write": alias.is_write}
    return data


def aten_schema(schema) -> dict:
    inputs, attributes = [], []
    for position, argument in enumerate(schema.arguments):
        value = aten_value(position, argument)
        (inputs if "option" in value else attributes).append(value)
    # The canonical signature retains SymInt and container element alias
    # annotations that are not exposed by every pybind Argument accessor.
    return {
        "dialect": "aten", "domain": "aten", "name": schema.name.removeprefix("aten::"),
        "overload": schema.overload_name, "since": None, "deprecated": False,
        "mutable": schema.is_mutable, "signature": str(schema),
        "inputs": inputs, "outputs": [aten_value(i, arg, output=True) for i, arg in enumerate(schema.returns)],
        "attributes": attributes, "types": {},
    }


def registry() -> dict:
    sources = {"onnx": str(onnx.__version__), "torch": str(torch.__version__)}
    if sources != EXPECTED:
        raise RuntimeError("Run the generator with the reviewed PyTorch and ONNX versions.")
    schemas = [onnx_schema(s) for s in onnx.defs.get_all_schemas_with_history()]
    schemas.extend(aten_schema(s) for s in torch._C._jit_get_all_schemas() if s.name.startswith("aten::"))

    def key(s):
        return s["dialect"], s["domain"], s["name"], s["overload"], s["since"] or 0

    if len({key(s) for s in schemas}) != len(schemas):
        raise ValueError("Duplicate schema key")
    return {"version": 1, "sources": sources, "operators": sorted(schemas, key=key)}


def serialize(data: dict) -> bytes:
    raw = json.dumps(data, ensure_ascii=True, allow_nan=False, separators=(",", ":"), sort_keys=True).encode("utf-8")
    output = io.BytesIO()
    with gzip.GzipFile(filename="", fileobj=output, mode="wb", compresslevel=9, mtime=0) as stream:
        stream.write(raw)
    return output.getvalue()


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="Verify the checked-in artifact without writing it.")
    args = parser.parse_args()
    data = registry()
    payload = serialize(data)
    if args.check:
        if not DESTINATION.is_file() or DESTINATION.read_bytes() != payload:
            raise SystemExit("Operator metadata differs from the checked-in schema file.")
    else:
        DESTINATION.write_bytes(payload)
    counts = {k: sum(item["dialect"] == k for item in data["operators"]) for k in ("onnx", "aten")}
    print(json.dumps({"bytes": len(payload), "sha256": hashlib.sha256(payload).hexdigest(), **counts}))


if __name__ == "__main__":
    main()
