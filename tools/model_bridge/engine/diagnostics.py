"""Finite diagnostics for installed models. Never relay an exception or an input value."""

from __future__ import annotations

import inspect
import re
import sys
from contextlib import contextmanager

from . import VERSION
from .contract import BridgeError, MESSAGES, TaskSelectionRequired, require

STAGES = ("signature", "binding", "processor", "capture", "translation", "objective")
IDENTIFIER = re.compile(r"[A-Za-z][A-Za-z0-9_]{0,95}")
MAX_ITEMS = 32


def installed(source) -> bool:
    kind = source if type(source) is str else source.kind
    return kind in ("transformers", "diffusers")


def _names(model) -> dict:
    """Only take argument names from the installed class, never from an instance or checkpoint."""
    cls = type(model)
    if not cls.__module__.startswith(("transformers.", "diffusers.")):
        return {}
    owner = sys.modules.get(cls.__module__)
    if owner is None or vars(owner).get(cls.__name__) is not cls:
        return {}
    try:
        forward = inspect.unwrap(inspect.getattr_static(cls, "forward"))
        if not inspect.isfunction(forward) or not forward.__module__.startswith(("transformers.", "diffusers.")):
            return {}
        signature = inspect.signature(forward, follow_wrapped=False, eval_str=False)
    except (AttributeError, TypeError, ValueError):
        return {}
    required, optional = [], []
    for parameter in signature.parameters.values():
        key = parameter.name
        if key in ("self", "cls") or parameter.kind in (parameter.VAR_KEYWORD, parameter.VAR_POSITIONAL):
            continue
        if IDENTIFIER.fullmatch(key):
            (required if parameter.default is inspect.Parameter.empty else optional).append(key)
    if len(required) > MAX_ITEMS or not (required or optional):
        return {}
    return {"required": required, "optional": optional[:MAX_ITEMS - len(required)]}


class Diagnostic(BridgeError):
    """The CLI rechecks every field when it receives the worker's response."""

    def __init__(self, code: str, data: dict, parameter_count: int = 0):
        require(type(code) is str and code in MESSAGES and type(data) is dict, "invalid_result")
        super().__init__(code)
        require(type(data.get("version")) is int and data["version"] == VERSION
                and type(data.get("stage")) is str and data["stage"] in STAGES, "invalid_result")
        extra = data.keys() - {"version", "stage"}
        if extra == {"required", "optional"}:
            require(data["stage"] == "signature" and type(data["required"]) is list
                    and type(data["optional"]) is list, "invalid_result")
            names = data["required"] + data["optional"]
            require(1 <= len(names) <= MAX_ITEMS and all(type(k) is str and IDENTIFIER.fullmatch(k) for k in names)
                    and len(names) == len(set(names)), "invalid_result")
        elif extra == {"invalidParameters"}:
            indices = data["invalidParameters"]
            require(data["stage"] == "objective" and code == "invalid_training" and type(indices) is list
                    and 1 <= len(indices) <= MAX_ITEMS and all(type(i) is int and 0 <= i < parameter_count
                    for i in indices) and sorted(set(indices)) == indices, "invalid_result")
        else:
            require(not extra, "invalid_result")
        self.data = data

    def report(self) -> dict:
        return super().report() | {"diagnostic": self.data}


def public_failure(error: BridgeError, *, library: bool) -> dict:
    # A local Python module can import BridgeError and raise its own subclass.
    # Do not dispatch a user-defined report method or echo its attributes.
    if library and type(error) in (TaskSelectionRequired, Diagnostic):
        return error.report()
    code = getattr(error, "code", None)
    return BridgeError(code if type(code) is str else "invalid_result").report()


def parameters(source, selected, valid) -> None:
    indices = [i for i, key in enumerate(selected) if key not in valid][:MAX_ITEMS]
    if not indices:
        return
    if installed(source):
        raise Diagnostic("invalid_training", {
            "version": VERSION, "stage": "objective", "invalidParameters": indices,
        }, len(selected))
    raise BridgeError("invalid_training")


@contextmanager
def stage(source, label: str, *, model=None, fallback: str | None = None):
    """Preserve the innermost known phase and pass resource or selection failures through."""
    try:
        yield
    except (ImportError, MemoryError, PermissionError):
        raise
    except Exception as error:
        if isinstance(error, BridgeError):
            if type(error) is not BridgeError or not installed(source):
                raise
            code = error.code
        elif fallback is not None:
            code = fallback
            if not installed(source):
                raise BridgeError(code) from error
        else:
            raise
        data = {"version": VERSION, "stage": label}
        if label == "signature" and model is not None and not getattr(source, "operation", None):
            data.update(_names(model))
        raise Diagnostic(code, data) from error
