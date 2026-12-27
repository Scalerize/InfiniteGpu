"""Parse the data-only request before importing PyTorch or any model code."""

from __future__ import annotations

import hashlib
import json
import math
import re
from dataclasses import dataclass, field
from pathlib import Path
from typing import TYPE_CHECKING, Any

from . import VERSION

if TYPE_CHECKING:
    from .structured_inputs import Relation

MIB = 1 << 20
MAX_METADATA = 32 * MIB
MAX_REQUEST = 2 * MIB
MAX_REPORT = 128 * 1024
MAX_TENSORS = 128
MAX_TRAINABLE = 1023
MAX_RANK = 16
MAX_DIM = 2**31 - 1
MAX_BYTES = 2**63 - 1
NAME = re.compile(r"[A-Za-z][A-Za-z0-9_]{0,95}\Z")
KEY = re.compile(r"[A-Za-z0-9_.-]{1,512}\Z")
VALUE_NAME = re.compile(r"[A-Za-z0-9_.:/-]{1,512}\Z")
DIGEST = re.compile(r"[0-9a-f]{64}\Z")
COMMIT = re.compile(r"[0-9a-f]{40}\Z")
ITEM_BYTES = {
    "bool": 1, "uint8": 1, "int8": 1, "int16": 2, "int32": 4,
    "int64": 8, "float16": 2, "bfloat16": 2, "float32": 4, "float64": 8,
    "uint16": 2, "uint32": 4, "uint64": 8, "float8_e4m3fn": 1, "float8_e5m2": 1,
}

# Error text is never interpolated from the model, its path, arguments or inputs.
MESSAGES = {
    "invalid_request": "Check the version and the fields of the model request.",
    "invalid_path": "Provide files in the request directory without links or parent paths.",
    "invalid_source": "Use a local model directory or the authorized Python source file.",
    "unsupported_model": "Choose an installed model class or provide the model definition.",
    "task_selection_required": "Choose a compatible installed head and confirm the intended computation.",
    "head_selection_required": "Choose the parameter names for the prediction head.",
    "unsafe_source": "Only installed library code and local SafeTensors are accepted.",
    "untrusted_code": "Python code requires a matching SHA-256 approval from the caller.",
    "dynamic_denied": "Dynamic execution requires explicit authorization on this PC.",
    "invalid_signature": "Provide named tensor inputs, outputs and valid dimension ranges.",
    "invalid_forecast": "Use the automatic forecast or provide one past_values series, a patch-aligned context and the matching steps range.",
    "shape_mismatch": "Match input types, shapes and shared dimensions to the signature.",
    "unsupported_guard": "Use a fixed shape, an explicit torch.cond or an authorized dynamic runtime.",
    "invalid_weights": "The checkpoint names, types, shapes or byte ranges do not match.",
    "missing_base": "Provide the base model separately from the adapter configuration and weights.",
    "invalid_adapter": "Check the adapter targets, factors, tensor pairs and base model dimensions.",
    "unsupported_adapter": "This adapter variant cannot be represented by the installed compatibility runtime.",
    "invalid_processor": "Check the local processor files and the supplied input.",
    "unsupported_processor": "Use a locally supported processor and matching model inputs.",
    "context_exceeded": "Shorten the text to fit the selected model and token limit.",
    "sampling_rate_mismatch": "Provide a PCM WAV at the sample rate declared by this model.",
    "invalid_generation": "Check the generation length, task and special token identifiers.",
    "unsupported_generation": "Choose a compatible causal or encoder-decoder language model.",
    "unsupported_state": "The program needs state or side effects that cannot be exported safely.",
    "invalid_training": "Provide a scalar loss and differentiable parameters or inputs.",
    "unsupported_graph": "The exported graph uses operations outside the ONNX contract.",
    "dynamic_required": "This program could not be exported. Use an authorized dynamic runtime.",
    "execution_failed": "The model did not run with these inputs and settings.",
    "missing_dependency": "Install the pinned dependencies in the dedicated bridge environment.",
    "limit_exceeded": "The operation exceeds this PC's configured resource limits.",
    "timeout": "The bridge exceeded the permitted execution time.",
    "isolation_failed": "The operating system could not enforce the worker limits.",
    "forbidden_operation": "A network, process or file operation was not permitted.",
    "invalid_result": "The worker did not produce a complete, verified result.",
    "destination_exists": "Select a new output directory.",
    "cancelled": "The operation was cancelled.",
}


class BridgeError(Exception):
    def __init__(self, code: str):
        self.code = code if code in MESSAGES else "invalid_result"
        super().__init__(self.code)

    def report(self) -> dict[str, Any]:
        return {"ok": False, "code": self.code, "message": MESSAGES[self.code]}


class TaskSelectionRequired(BridgeError):
    def __init__(self, choices: list[dict]):
        super().__init__("task_selection_required")
        require(type(choices) is list and 1 <= len(choices) <= 32, "invalid_result")
        for item in choices:
            require(type(item) is dict and item.keys() == {"task", "className"}
                    and type(item["task"]) is str and re.fullmatch(r"[a-z0-9][a-z0-9_-]{0,95}", item["task"])
                    and type(item["className"]) is str and NAME.fullmatch(item["className"]), "invalid_result")
        self.choices = choices

    def report(self) -> dict[str, Any]:
        return super().report() | {"choices": self.choices}


def require(condition: object, code: str = "invalid_request") -> None:
    if not condition:
        raise BridgeError(code)


def unique_pairs(items: list[tuple[str, Any]]) -> dict[str, Any]:
    result = {}
    for key, value in items:
        require(key not in result)
        result[key] = value
    return result


def decode(data: bytes, code: str = "invalid_request") -> dict[str, Any]:
    def invalid(_):
        raise BridgeError(code)

    try:
        result = json.loads(data.decode("utf-8-sig"), object_pairs_hook=unique_pairs, parse_constant=invalid)
        require(type(result) is dict, code)
        return result
    except (ValueError, RecursionError, BridgeError) as error:
        raise BridgeError(code) from error


def read_limited(file: Path, limit: int, code: str = "limit_exceeded") -> bytes:
    try:
        with file.open("rb") as stream:
            data = stream.read(limit + 1)
    except OSError as error:
        raise BridgeError("invalid_path") from error
    require(len(data) <= limit, code)
    return data


def hashed(file: Path) -> str:
    with file.open("rb") as handle:
        return hashlib.file_digest(handle, "sha256").hexdigest()


def is_link(path: Path) -> bool:
    return path.is_symlink() or (hasattr(path, "is_junction") and path.is_junction())


def local(root: Path, value: str, folder: bool = False) -> Path:
    require(type(value) is str and 0 < len(value) <= 1024, "invalid_path")
    target = root
    for part in value.split("/"):
        require(re.fullmatch(r"[a-zA-Z0-9_. -]{1,255}", part) and not part.endswith((".", " "))
                and part not in (".", "..") and not Path(part).is_reserved(), "invalid_path")
        target = target / part
        require(not is_link(target), "invalid_path")
    require((target.is_dir() if folder else target.is_file()) and target.resolve().is_relative_to(root),
            "invalid_path")
    return target


def number(value: Any, minimum: int = 0, maximum: int = MAX_DIM) -> int:
    require(type(value) is int and minimum <= value <= maximum)
    return value


def name(value: Any) -> str:
    require(type(value) is str and NAME.fullmatch(value), "invalid_signature")
    return value


def fields(payload: Any, allowed: str, required: str = "") -> dict[str, Any]:
    require(type(payload) is dict and payload.keys() <= set(allowed.split())
            and set(required.split()) <= payload.keys())
    return payload


def unique(values: list[str], code: str = "invalid_signature") -> None:
    require(len(set(values)) == len(values), code)


def byte_count(dtype: str, shape: tuple[int, ...] | list[int]) -> int:
    require(dtype in ITEM_BYTES and len(shape) <= MAX_RANK, "invalid_signature")
    count = ITEM_BYTES[dtype]
    for size in shape:
        count *= number(size)
        require(count <= MAX_BYTES, "limit_exceeded")
    return count


@dataclass(frozen=True)
class Limits:
    timeout: int = 180
    memory_mib: int = 4096
    input_mib: int = 256
    output_mib: int = 512
    state_mib: int = 1024

    def validate(self) -> None:
        number(self.timeout, 1, 3600)
        number(self.memory_mib, 512, 262144)
        for value in (self.input_mib, self.output_mib, self.state_mib):
            number(value, 1, self.memory_mib)


@dataclass(frozen=True)
class Dimension:
    minimum: int
    maximum: int
    example: int

    def value(self) -> dict[str, int]:
        return {"min": self.minimum, "max": self.maximum}


@dataclass(frozen=True)
class TensorInput:
    name: str
    dtype: str
    shape: tuple[str | int, ...]
    file: Path | None = None

    def value(self) -> dict[str, Any]:
        return {"name": self.name, "dtype": self.dtype, "shape": list(self.shape), "role": "input"}


@dataclass(frozen=True)
class Objective:
    kind: str
    output: str
    target: str


@dataclass(frozen=True)
class Frozen:
    selection: str
    receipt: Path | None = None
    state: Path | None = None


@dataclass(frozen=True)
class Training:
    loss: str
    parameters: tuple[str, ...] | None
    inputs: tuple[str, ...]
    objective: Objective | None = None
    artifacts: str | None = None
    frozen: Frozen | None = None


@dataclass(frozen=True)
class SharedViews:
    header_sha256: str
    pairs: tuple[tuple[int, int], ...]

    @classmethod
    def parse(cls, raw):
        item = fields(raw, "headerSha256 pairs", "headerSha256 pairs")
        digest, pairs = item["headerSha256"], item["pairs"]
        require(type(digest) is str and DIGEST.fullmatch(digest)
                and type(pairs) is list and 0 < len(pairs) < 131072, "invalid_weights")
        # Every alias has exactly one earlier representative. No chains,
        # cycles or reassignments. The directory supplies the final bound.
        links = {}
        previous = -1
        for pair in pairs:
            require(type(pair) is list and len(pair) == 2, "invalid_weights")
            anchor, index = pair
            require(type(anchor) is int and type(index) is int and 0 <= anchor < index < 131072
                    and anchor not in links and index > previous, "invalid_weights")
            links[index] = anchor
            previous = index
        return cls(digest, tuple((root, target) for target, root in links.items()))


@dataclass(frozen=True)
class Header:
    file: str
    size: int
    component: str | None = None
    shared_views: SharedViews | None = None


@dataclass(frozen=True)
class Adapter:
    path: Path
    revision: str | None
    scale: float
    external: tuple[Header, ...]


@dataclass(frozen=True)
class Processor:
    path: Path
    sha256: str


@dataclass(frozen=True)
class MediaProcessor(Processor):
    kind: str
    file: Path
    file_sha256: str


@dataclass(frozen=True)
class GeneratingMediaProcessor(MediaProcessor):
    max_new_tokens: int


@dataclass(frozen=True)
class MultimodalProcessor(MediaProcessor):
    text: str
    max_length: int


@dataclass(frozen=True)
class TextProcessor(Processor):
    text: str
    text_pair: str | None
    max_length: int
    max_new_tokens: int | None = None


@dataclass(frozen=True)
class Source:
    kind: str
    path: Path
    entry: str | None
    revision: str | None
    component: str | None
    weights: Path | None
    external: tuple[Header, ...]
    config_only: bool
    code: bytes | None
    task: str | None = None
    adapters: tuple[Adapter, ...] = ()
    operation: str | None = None
    processor: Processor | None = None

    @property
    def pipeline(self) -> bool:
        return bool(self.external and self.external[0].component is not None)


@dataclass(frozen=True)
class Forecast:
    layout: str
    context: int
    horizon: int
    width: int


@dataclass(frozen=True)
class Request:
    source: Source
    inputs: tuple[TensorInput, ...]
    dimensions: dict[str, Dimension]
    outputs: tuple[str, ...]
    output_paths: dict[str, str]
    training: Training | None
    constants: dict[str, str | int | float | bool | None]
    positional: bool
    seed: int
    fingerprint: str
    input_tree: dict | list | None = None
    relations: dict[str, Relation] = field(default_factory=dict)
    forecast: Forecast | None = None

    @property
    def mode(self) -> str:
        return "gradients" if self.training else "inference"


def _headers(directory: Path, external: Any, allowed: bool, components: bool = False,
             *, native_headers: bool = False) -> tuple[Header, ...]:
    require(type(external) is list and len(external) <= 8192)
    require(not external or allowed, "invalid_weights")
    headers = []
    keys = "file bytes" + (" component" if components else "") + (" sharedViews" if native_headers else "")
    for i, item in enumerate(external):
        record = fields(item, keys, "file bytes")
        file = record["file"]
        require(type(file) is str and file.endswith(".safetensors") and " " not in file, "invalid_weights")
        role = name(record["component"]) if "component" in record else None
        views = SharedViews.parse(record["sharedViews"]) if "sharedViews" in record else None
        if role or views:
            require(file == f"state-{i:05d}.safetensors", "invalid_weights")
        local(directory, file)
        headers.append(Header(file, number(record["bytes"], 9, MAX_BYTES), role, views))
    require(len({h.component is None for h in headers}) <= 1, "invalid_weights")
    unique([h.file.casefold() for h in headers], "invalid_weights")
    return tuple(headers)


def _adapters(root: Path, base: Path, payload: Any, headers: tuple[Header, ...]) -> tuple[Adapter, ...]:
    require(type(payload) is list and len(payload) <= MAX_TENSORS, "invalid_adapter")
    adapters = []
    aliases = [h.file.casefold() for h in headers]
    for spec in payload:
        fields(spec, "path revision scale externalWeights", "path")
        path = local(root, spec["path"], folder=True)
        require(not path.is_relative_to(base) and not base.is_relative_to(path), "invalid_adapter")
        revision = spec.get("revision")
        require(revision is None or type(revision) is str and COMMIT.fullmatch(revision), "invalid_adapter")
        factor = spec.get("scale", 1.0)
        require(type(factor) in (float, int) and -3.4e38 <= factor <= 3.4e38, "invalid_adapter")
        shards = _headers(path, spec.get("externalWeights", []), bool(headers) and revision is not None)
        require(bool(shards) == bool(headers), "invalid_adapter")
        aliases.extend(h.file.casefold() for h in shards)
        adapters.append(Adapter(path, revision, float(factor), shards))
    unique(aliases, "invalid_adapter")
    unique([str(a.path).casefold() for a in adapters], "invalid_adapter")
    return tuple(adapters)


def _source(root: Path, payload: Any, trust: str | None, exporting: bool, *, native_headers: bool = False) -> Source:
    data = fields(payload, "kind path entry className revision component task weights externalWeights configOnly adapters operation processor",
                  "kind path")
    kind = data["kind"]
    require("processor" not in data or (kind == "transformers" and exporting), "invalid_processor")
    require(kind in ("module", "transformers", "diffusers", "onnx"), "invalid_source")
    path = local(root, data["path"], folder=kind in ("transformers", "diffusers"))
    revision = data.get("revision")
    require(revision is None or type(revision) is str and COMMIT.fullmatch(revision))
    if kind == "onnx":
        fields(data, "kind path revision")
        require(exporting and path.suffix == ".onnx", "invalid_source")
        return Source(kind, path, None, revision, None, None, (), False, None)
    if kind == "module":
        require(not (data.keys() & {"configOnly", "className", "component", "task", "adapters", "operation"}))
        require(path.suffix == ".py", "invalid_source")
        code = read_limited(path, MIB)
        require(trust is not None and type(trust) is str and DIGEST.fullmatch(trust.lower())
                and hashlib.sha256(code).hexdigest() == trust.lower(), "untrusted_code")
        weights = local(root, data["weights"]) if "weights" in data else None
        require(weights is None or weights.suffix == ".safetensors", "unsafe_source")
        headers = _headers(path.parent, data.get("externalWeights", []),
                           exporting and weights is None and revision is not None, native_headers=native_headers)
        return Source(kind, path, name(data.get("entry", "build")), revision, None, weights, headers, False, code)

    require("entry" not in data and "weights" not in data)
    entry = name(data["className"]) if "className" in data else None
    component = name(data["component"]) if "component" in data else None
    require(component is None or kind == "diffusers")
    operation = data.get("operation")
    require(operation is None or kind == "diffusers" and operation in ("encode", "decode"), "invalid_source")
    config_only = data.get("configOnly", False)
    require(type(config_only) is bool)
    task = data.get("task")
    require(task is None or type(task) is str and re.fullmatch(r"[a-z0-9][a-z0-9_-]{0,95}", task),
            "invalid_source")
    headers = _headers(path, data.get("externalWeights", []), exporting and not config_only and revision is not None,
                       components=kind == "diffusers" and not component and not operation, native_headers=native_headers)
    if headers and headers[0].component:
        fields(data, "kind path revision task externalWeights", "kind path revision task externalWeights")
        roles = {h.component for h in headers}
        require(1 <= len(roles) <= 32 and len(roles) == len({role.casefold() for role in roles}), "invalid_weights")
    adapters = _adapters(root, path, data.get("adapters", []), headers)
    require(not adapters or not config_only, "invalid_adapter")
    processor = None
    if "processor" in data:
        from .diagnostics import stage
        from .processing import specification
        with stage(kind, "processor"):
            require(headers and not config_only, "invalid_processor")
            processor = specification(root, data["processor"])
            require(not processor.path.is_relative_to(path) and not path.is_relative_to(processor.path), "invalid_path")
    return Source(kind, path, entry, revision, component, None, headers, config_only, None, task, adapters, operation,
                  processor)


def _dimensions(payload: Any) -> dict[str, Dimension]:
    require(type(payload) is dict and len(payload) <= MAX_TENSORS, "invalid_signature")
    result = {}
    for key, raw in payload.items():
        spec = fields(raw, "min max example", "min max")
        minimum = number(spec["min"], 1)
        maximum = number(spec["max"], minimum + 1)
        example = number(spec.get("example", max(2, minimum)), minimum, maximum)
        result[name(key)] = Dimension(minimum, maximum, example)
    return result


def _inputs(root: Path, payload: Any, dimensions: dict[str, Dimension], exporting: bool) -> tuple[TensorInput, ...]:
    require(type(payload) is list and len(payload) <= MAX_TENSORS, "invalid_signature")
    result = []
    symbols = set()
    for raw in payload:
        item = fields(raw, "name dtype shape file", "name dtype shape")
        shape = item["shape"]
        dtype = item["dtype"]
        require(type(dtype) is str and dtype in ITEM_BYTES and type(shape) is list and len(shape) <= MAX_RANK,
                "invalid_signature")
        for size in shape:
            if type(size) is str:
                require(size in dimensions, "invalid_signature")
                symbols.add(size)
            else:
                number(size)
        file = local(root, item["file"]) if "file" in item else None
        require(file is None or file.suffix == ".npy", "invalid_path")
        require(exporting or file is not None, "invalid_signature")
        result.append(TensorInput(name(item["name"]), dtype, tuple(shape), file))
    unique([t.name for t in result])
    require(symbols == dimensions.keys(), "invalid_signature")
    return tuple(result)


def _training(payload: Any, inputs: tuple[TensorInput, ...], outputs: tuple[str, ...],
              onnx: bool = False, supervised: bool = False, frozen_source: Source | None = None) -> Training | None:
    if payload is None:
        require(not onnx, "invalid_training")
        return None
    allowed = "loss parameters inputs artifacts" + (" objective" if onnx or supervised else "")
    data = fields(payload, allowed + (" frozen" if frozen_source else ""))
    artifacts = data.get("artifacts")
    require(artifacts in (None, "sgd"), "invalid_training")
    frozen = None
    if frozen_source:
        from .frozen_contract import specification
        frozen = specification(frozen_source, data)
    require(("loss" in data) != ("objective" in data), "invalid_training")
    loss = data.get("loss", "loss")
    require(type(loss) is str and VALUE_NAME.fullmatch(loss)
            and (onnx or "objective" in data or loss in outputs), "invalid_training")
    objective = None
    if "objective" in data:
        spec = fields(data["objective"], "kind output target", "kind output target")
        require(spec["kind"] in ("mse", "crossEntropy") and type(spec["output"]) is str
                and VALUE_NAME.fullmatch(spec["output"]), "invalid_training")
        objective = Objective(spec["kind"], spec["output"], name(spec["target"]))
        if not onnx:
            require(NAME.fullmatch(objective.output) and (not outputs or outputs == (objective.output,))
                    and objective.target not in {t.name for t in inputs}
                    and len({loss, objective.target, objective.output}) == 3, "invalid_training")
    parameters = data.get("parameters")
    pattern = VALUE_NAME if onnx else KEY
    if parameters is not None:
        require(type(parameters) is list and len(parameters) <= (MAX_TRAINABLE if frozen else MAX_TENSORS)
                and all(type(p) is str and pattern.fullmatch(p) for p in parameters), "invalid_training")
        unique(parameters, "invalid_training")
    names = data.get("inputs", [])
    require(type(names) is list and len(names) <= MAX_TENSORS and all(
        type(i) is str and VALUE_NAME.fullmatch(i) and (onnx or i in {t.name for t in inputs})
        for i in names), "invalid_training")
    unique(names, "invalid_training")
    require(bool(parameters) if onnx else parameters != [] or names, "invalid_training")
    return Training(loss, tuple(parameters) if parameters is not None else None, tuple(names), objective, artifacts,
                    frozen)


def read_request(file: Path, trust: str | None, exporting: bool, *, native_headers: bool = False) -> Request:
    raw = read_limited(file, MAX_REQUEST)
    data = fields(decode(raw), "version source inputs outputs outputPaths dimensions training constants positional "
                  "seed inputTree relations", "version source")
    require(number(data["version"]) == VERSION)
    source = _source(file.parent, data["source"], trust, exporting, native_headers=native_headers)
    if source.processor:
        require(not (data.keys() & {"inputs", "dimensions", "training", "positional", "inputTree", "relations"})
                and not data.get("constants"), "invalid_processor")
        if isinstance(source.processor, GeneratingMediaProcessor):
            require(source.task == "auto" and not data.keys() & {"outputs", "outputPaths"}, "invalid_generation")
        elif isinstance(source.processor, TextProcessor) and source.processor.max_new_tokens:
            require(source.task in ("auto", "text-generation", "text2text-generation")
                    and not data.keys() & {"outputs", "outputPaths"}, "invalid_generation")
    if source.pipeline:
        from .pipeline_contract import profile
        fields(data, "version source constants", "constants")
        constants = profile(source.task, data["constants"])
        return Request(source, (), {}, (), {}, None, constants, False, 0, hashlib.sha256(raw).hexdigest())
    if source.kind == "onnx":
        fields(data, "version source training")
        training = _training(data.get("training"), (), (), onnx=True)
        return Request(source, (), {}, (), {}, training, {}, False, 0, hashlib.sha256(raw).hexdigest())
    dimensions = _dimensions(data.get("dimensions", {}))
    inputs = _inputs(file.parent, data.get("inputs", []), dimensions, exporting)
    listed = data.get("outputs", [])
    require(type(listed) is list and len(listed) <= MAX_TENSORS, "invalid_signature")
    outputs = tuple(name(key) for key in listed)
    require(outputs or source.kind != "module", "invalid_signature")
    require(inputs or "inputs" in data or (source.kind in ("transformers", "diffusers") and exporting),
            "invalid_signature")
    unique([i.name for i in inputs] + list(outputs))
    paths = data.get("outputPaths", {})
    require(type(paths) is dict and paths.keys() <= set(outputs)
            and all(type(p) is str and KEY.fullmatch(p) and all(t.isdecimal() or NAME.fullmatch(t)
                    for t in p.split(".")) for p in paths.values()), "invalid_signature")
    constants = data.get("constants", {})
    require(type(constants) is dict and len(constants) <= MAX_TENSORS)
    for key, value in constants.items():
        name(key)
        require(value is None or type(value) is bool or type(value) is int and abs(value) <= MAX_BYTES
                or type(value) is float and math.isfinite(value)
                or type(value) is str and len(value) <= 4096)
    require(not (constants.keys() & {i.name for i in inputs}))
    positional = data.get("positional", False)
    require(type(positional) is bool)
    rules, structure = {}, None
    if "relations" in data:
        from .structured_inputs import relations
        rules = relations(data["relations"], dimensions, data.get("dimensions", {}))
    if "inputTree" in data:
        from .structured_inputs import tree
        require(inputs and not source.operation, "invalid_signature")
        structure = tree(data["inputTree"], inputs, constants, positional)
    supervised = exporting and not source.config_only and (source.kind == "transformers" or bool(source.external))
    training = _training(data.get("training"), inputs, outputs, supervised=supervised,
                         frozen_source=source if supervised and source.external else None)
    if training and training.frozen:
        require(source.path == file.parent / ("model.py" if source.kind == "module" else "snapshot"), "invalid_path")
        if source.kind != "transformers":
            require(inputs and outputs, "invalid_signature")
    require(exporting or not training or not training.artifacts, "invalid_training")
    require(not training or not source.adapters or training.frozen, "unsupported_adapter")
    request = Request(source, inputs, dimensions, outputs, paths, training, constants, positional,
                      number(data.get("seed", 0), 0, MAX_BYTES), hashlib.sha256(raw).hexdigest(), structure, rules)
    if structure:
        from .cache_contract import specification, validate
        if specification(structure):
            validate(request)
    return request
